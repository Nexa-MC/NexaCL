using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

namespace Nexa.Services.Logging;

/// <summary>
/// Persistent structured history. Logging never waits for disk IO or a consumer. Entries are
/// appended as JSON lines to one segment file that rotates into a single predecessor, so the
/// history never spreads into thousands of loose files. Per-entry files written by earlier
/// versions are folded into the segment and removed when the sink opens.
/// </summary>
public sealed class DurableDiagnosticHistorySink : ILogSink, IAsyncDisposable
{
    public const int MaximumEntries = 1024;
    internal const string CurrentSegment = "history.jsonl", PreviousSegment = "history.1.jsonl";
    private const int MaximumLineBytes = 4096;
    private readonly string _directory;
    private readonly Channel<LogEntry> _queue = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(128)
    { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly SemaphoreSlim _segments = new(1, 1);
    private readonly Task _writer;
    private int _currentLines = -1;
    private long _writeFailures;
    public long WriteFailures => Interlocked.Read(ref _writeFailures);

    public DurableDiagnosticHistorySink(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("请选择绝对诊断目录。", nameof(directory));
        _directory = Path.GetFullPath(directory);
        try { FoldLegacyEntries(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { Interlocked.Increment(ref _writeFailures); }
        _writer = Task.Run(WriteLoopAsync);
    }

    public void Write(LogEntry entry, string formattedLine)
    {
        if (entry.Operation is not { } facts || !Valid(entry.Module) || !Valid(facts.Name) || !Valid(facts.Stage) || !Enum.IsDefined(facts.Outcome)) return;
        if (facts.Instance is { } instance && !DiagnosticInstanceIdentity.Valid(instance)) return;
        // Neither Message nor ExceptionText is retained by the queue.
        _queue.Writer.TryWrite(entry with { Message = "", ExceptionText = null });
    }

    public async Task<IReadOnlyList<DurableDiagnosticEntry>> ReadAsync(CancellationToken token = default)
    {
        CheckLinks(_directory); if (!Directory.Exists(_directory)) return [];
        List<DurableDiagnosticEntry> entries = [];
        await _segments.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (string name in new[] { PreviousSegment, CurrentSegment })
            {
                string path = Path.Combine(_directory, name);
                if (!File.Exists(path)) continue;
                CheckLinks(path);
                if (new FileInfo(path).Length > (long)MaximumEntries * MaximumLineBytes) throw new IOException("诊断历史记录超过预算。");
                string[] lines = await File.ReadAllLinesAsync(path, token).ConfigureAwait(false);
                for (int i = 0; i < lines.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (lines[i].Length == 0) continue;
                    try { entries.Add(Parse(lines[i])); }
                    // A process ending mid-write leaves at most one torn final line.
                    catch (Exception error) when (i == lines.Length - 1 && error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
                }
            }
        }
        finally { _segments.Release(); }
        return Array.AsReadOnly(entries.OrderByDescending(x => x.Timestamp).Take(MaximumEntries).ToArray());
    }

    public async Task<IReadOnlyList<DurableDiagnosticEntry>> ReadForInstanceAsync(string instanceDirectory, CancellationToken token = default)
    {
        string scope = DiagnosticInstanceIdentity.ScopeHash(instanceDirectory);
        return Array.AsReadOnly((await ReadAsync(token).ConfigureAwait(false)).Where(x => x.Instance is { } instance
            && instance.ScopeHash.Equals(scope, StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    public async ValueTask DisposeAsync()
    { _queue.Writer.TryComplete(); await _writer.ConfigureAwait(false); }

    private async Task WriteLoopAsync()
    {
        await foreach (var entry in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            await _segments.WaitAsync().ConfigureAwait(false);
            try { AppendLines([Serialize(entry)]); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { Interlocked.Increment(ref _writeFailures); }
            finally { _segments.Release(); }
        }
    }

    private void AppendLines(IReadOnlyList<string> lines)
    {
        CheckLinks(_directory); Directory.CreateDirectory(_directory); CheckLinks(_directory);
        string current = Path.Combine(_directory, CurrentSegment);
        if (_currentLines < 0) _currentLines = File.Exists(current) ? File.ReadLines(current).Count(line => line.Length > 0) : 0;
        foreach (string line in lines)
        {
            if (_currentLines >= MaximumEntries)
            {
                // The predecessor keeps the older half of the budget readable after rotation.
                string previous = Path.Combine(_directory, PreviousSegment);
                CheckLinks(current); CheckLinks(previous);
                File.Move(current, previous, overwrite: true);
                _currentLines = 0;
            }
            CheckLinks(current);
            using (var file = new FileStream(current, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete, 4096))
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
                file.Write(bytes);
            }
            _currentLines++;
        }
    }

    /// <summary>Earlier versions wrote one file per entry; fold them into the segment, oldest first.</summary>
    private void FoldLegacyEntries()
    {
        CheckLinks(_directory); if (!Directory.Exists(_directory)) return;
        string[] legacy = Directory.EnumerateFiles(_directory, "*.json").Where(IsOwnedPath).Order(StringComparer.Ordinal).ToArray();
        string[] stale = Directory.EnumerateFiles(_directory, "*.part").Where(path => IsOwnedPath(Path.ChangeExtension(path, ".json"))).ToArray();
        foreach (string path in stale) File.Delete(path);
        if (legacy.Length == 0) return;
        List<string> lines = [];
        foreach (string path in legacy.Skip(Math.Max(0, legacy.Length - MaximumEntries)))
        {
            CheckLinks(path);
            if (new FileInfo(path).Length > MaximumLineBytes) continue;
            string text = File.ReadAllText(path).ReplaceLineEndings("").Trim();
            try { _ = Parse(text); lines.Add(text); }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IOException) { }
        }
        AppendLines(lines);
        foreach (string path in legacy) File.Delete(path);
    }

    private static string Serialize(LogEntry entry)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject(); json.WriteNumber("schema", 2); json.WriteString("timestamp", entry.Timestamp.ToString("O", CultureInfo.InvariantCulture));
            json.WriteString("module", entry.Module); json.WriteString("operation", entry.Operation!.Name); json.WriteString("stage", entry.Operation.Stage);
            json.WriteString("outcome", entry.Operation.Outcome.ToString());
            if (entry.Operation.Instance is { } instance) WriteInstance(json, instance);
            json.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static DurableDiagnosticEntry Parse(string line)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(line) > MaximumLineBytes) throw new IOException("诊断历史记录超过预算。");
        using var doc = JsonDocument.Parse(line); var root = doc.RootElement;
        int schema = root.GetProperty("schema").GetInt32();
        if (schema is not (1 or 2)) throw new IOException("诊断历史版本不支持。");
        string module = root.GetProperty("module").GetString()!, operation = root.GetProperty("operation").GetString()!, stage = root.GetProperty("stage").GetString()!;
        if (!Valid(module) || !Valid(operation) || !Valid(stage) || !Enum.TryParse<DiagnosticOperationOutcome>(root.GetProperty("outcome").GetString(), out var outcome) || !Enum.IsDefined(outcome)) throw new IOException("诊断历史内容无效。");
        return new(DateTimeOffset.ParseExact(root.GetProperty("timestamp").GetString()!, "O", CultureInfo.InvariantCulture), module, operation, stage, outcome)
        { Instance = schema == 2 ? ReadInstance(root) : null };
    }

    private static void WriteInstance(Utf8JsonWriter json, DiagnosticInstanceContext instance)
    {
        json.WriteStartObject("instance"); json.WriteString("scopeHash", instance.ScopeHash); json.WriteString("sessionId", instance.SessionId.ToString("N"));
        if (instance.ExitCode is { } code) json.WriteNumber("exitCode", code);
        if (instance.FailureCode is { } failure) json.WriteString("failureCode", failure);
        if (instance.StartedAt is { } started) json.WriteString("startedAt", started.ToString("O", CultureInfo.InvariantCulture));
        if (instance.EndedAt is { } ended) json.WriteString("endedAt", ended.ToString("O", CultureInfo.InvariantCulture));
        if (instance.LaunchDurationMilliseconds is { } duration) json.WriteNumber("launchDurationMilliseconds", duration);
        json.WriteEndObject();
    }

    private static DiagnosticInstanceContext? ReadInstance(JsonElement root)
    {
        if (!root.TryGetProperty("instance", out var value)) return null;
        var instance = new DiagnosticInstanceContext(value.GetProperty("scopeHash").GetString()!, Guid.ParseExact(value.GetProperty("sessionId").GetString()!, "N"))
        {
            ExitCode = value.TryGetProperty("exitCode", out var code) ? code.GetInt32() : null,
            FailureCode = value.TryGetProperty("failureCode", out var failure) ? failure.GetString() : null,
            StartedAt = value.TryGetProperty("startedAt", out var started) ? DateTimeOffset.ParseExact(started.GetString()!, "O", CultureInfo.InvariantCulture) : null,
            EndedAt = value.TryGetProperty("endedAt", out var ended) ? DateTimeOffset.ParseExact(ended.GetString()!, "O", CultureInfo.InvariantCulture) : null,
            LaunchDurationMilliseconds = value.TryGetProperty("launchDurationMilliseconds", out var duration) ? duration.GetInt64() : null
        };
        if (!DiagnosticInstanceIdentity.Valid(instance)) throw new IOException("实例诊断事实无效。");
        return instance;
    }

    private static bool IsOwnedPath(string path)
    {
        string basename = Path.GetFileNameWithoutExtension(path);
        if (basename.Length != 52 || basename[19] != '-') return false;
        for (int i = 0; i < 19; i++) if (!char.IsAsciiDigit(basename[i])) return false;
        return Guid.TryParseExact(basename.AsSpan(20), "N", out _);
    }

    private static bool Valid(string value) => value.Length is > 0 and <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+' or ' ');
    private static void CheckLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        { try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("诊断目录不能包含链接。"); } catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { } }
    }
}
