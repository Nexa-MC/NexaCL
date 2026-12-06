using Nexa.Services.Minecraft.Install;
using Nexa.Xsr;
using Nexa.Xsr.Renderer;
using Nexa.Xsr.Renderer.Nxml;
using Nexa.Xsr.Runtime;

namespace Nexa.Desktop.Ui;

internal sealed partial class LaunchPageController
{
    private readonly XsrCommandRouter? _installCatalogCommands;
    private readonly XsrQueryRouter? _installCatalogQueries;
    private readonly XsrCommandRouter? _installRunCommands;
    private Task _installPrefetchTask = Task.CompletedTask;
    private void PrefetchInstallCatalog(string game)
    {
        if (_installCatalogCommands is not null && _installCatalogCommands.TryResolve(InstallCatalogRoutes.Prefetch, out XsrCommandId id))
            _installPrefetchTask = _installCatalogCommands.Dispatch(id, new InstallCatalogPrefetchCommand(game), cancellationToken: _lifetimeCancellation.Token).Completion;
    }
    private static InstallLoader? ParseInstallLoader(string? value) => Enum.TryParse(value?.Replace(" ", "", StringComparison.Ordinal), ignoreCase: true, out InstallLoader loader) ? loader : null;
    private void ResetInstallSelection()
    {
        _editingInstall = false;
        _installEdit = null;
        _installEditRead = null;
        SetInstallEditorLabels(false);
        _ = ReplaceDraft(new(false, "", null, [], []));
        _activeJavaInstallPage = "JavaMinecraftPage";
        _catalogRequest = "";
        _catalogSearch = "";
        _catalogRevision = -1;
        _shell.Renderer.SetTextInputValue(_javaInstallEntities["JavaInstallVersionInput"], "");
        UpdateJavaInstallSubpageVisibility("JavaMinecraftPage");
    }
    private void ChooseInstallGame(string version)
    {
        if (_editingInstall) return;
        _ = ReplaceDraft(new(true, version, null, [], []));
        UpdateJavaInstallSubpageVisibility();
        PrefetchInstallCatalog(version);
        _locateCatalogSelection = true;
        _catalogRevision = -1;
    }
    private Task _installCatalogTask = Task.CompletedTask;
    private string _catalogRequest = "";
    private long _catalogRevision = -1;
    private long _catalogStateRevision = -1;
    private int _catalogFirst = -1, _catalogCount;
    private bool _locateCatalogSelection;
    private string _catalogSearch = "";
    private long _filteredRevision = -1;
    private IReadOnlyList<InstallCatalogVersion> _filteredGames = [];
    private IReadOnlyList<InstallCatalogVersion>? _orderedGamesSource;
    private IReadOnlyList<InstallCatalogVersion> _orderedGames = [];
    private readonly Dictionary<string, InstallCatalogSnapshot> _catalogCache = [];
    private string CurrentCatalogKey => ActiveCatalogLoader is null ? "games" : _selectedInstallVersion + ":" + _activeJavaInstallPage;
    private readonly Dictionary<string, XsrUiEntityId> _catalogHosts = [];
    private readonly Dictionary<XsrUiEntityId, InstallCatalogVersion> _catalogRows = [];
    private readonly Dictionary<string, XsrUiEntityId> _catalogStatus = [];
    private static readonly XsrSemanticId CatalogSelect = XsrSemanticId.Parse("ui.install.catalog.select");
    private static readonly XsrSemanticId CatalogRetry = XsrSemanticId.Parse("ui.install.catalog.retry");
    private readonly Dictionary<string, (XsrUiEntityId Before, XsrUiEntityId After)> _catalogSpacers = [];
    private static readonly double InstallRowHeight = LaunchInstallText.Metric("catalog").Height!.Value;
    private readonly Dictionary<string, XsrUiVirtualLayoutMetrics> _installVirtualMetrics = [];
    private XsrUiVirtualLayoutMetrics ReadInstallVirtualMetrics(string pageKey, XsrUiScroll scroll)
    {
        var previous = _installVirtualMetrics.GetValueOrDefault(pageKey);
        var metrics = LaunchInstallText.Metric("catalog");
        double oldHeight = previous.ItemHeight > 0 ? previous.ItemHeight : InstallRowHeight;
        double oldSpacing = previous.ItemHeight > 0 ? previous.Spacing : metrics.Spacing;
        if (!_shell.Renderer.TryGetVirtualLayoutMetrics(_catalogHosts[pageKey], out var next))
            return new(0, 0, metrics.MaxWidth!.Value, oldHeight, oldSpacing, 1, (int)metrics.MaxHeight!.Value);
        _installVirtualMetrics[pageKey] = next;
        if (oldHeight != next.ItemHeight || oldSpacing != next.Spacing || previous.ItemWidth != next.ItemWidth)
        {
            scroll.OffsetY = Math.Max(0, scroll.OffsetY) / (oldHeight + oldSpacing) * (next.ItemHeight + next.Spacing);
            _catalogRevision = -1;
        }
        return next;
    }
    private static string InstallRowMargin(double spacing)
    {
        var margin = LaunchInstallText.Metric("catalog").Margin;
        return string.Join(',', new[] { margin.Left, margin.Top, margin.Right, spacing }.Select(InstallNumber));
    }
    private static readonly int InstallOverscan = (int)LaunchInstallText.Metric("catalog").Padding.Left;
    private static readonly int InstallExtraRows = (int)LaunchInstallText.Metric("catalog").Width!.Value;
    private static readonly double InstallCenterInset = LaunchInstallText.Metric("catalog").MinHeight!.Value;
    private InstallLoader? ActiveCatalogLoader => (_activeJavaInstallPage == "JavaOptiFabricPage" ? "OptiFabric" : _activeJavaInstallPage == "JavaFabricApiPage" ? "Fabric API" : _activeJavaInstallPage == "JavaQslPage" ? "QSL" : JavaInstallSubpages.First(p => p.PageKey == _activeJavaInstallPage).Loader) switch
    {
        "Fabric API" => InstallLoader.FabricApi,
        "QSL" => InstallLoader.Qsl,
        "OptiFabric" => InstallLoader.OptiFabric,
        "Forge" => InstallLoader.Forge,
        "Cleanroom" => InstallLoader.Cleanroom,
        "NeoForge" => InstallLoader.NeoForge,
        "Fabric" => InstallLoader.Fabric,
        "Legacy Fabric" => InstallLoader.LegacyFabric,
        "Quilt" => InstallLoader.Quilt,
        "LabyMod" => InstallLoader.LabyMod,
        "OptiFine" => InstallLoader.OptiFine,
        "LiteLoader" => InstallLoader.LiteLoader,
        _ => null,
    };
    /// <summary>Names the source being fetched (e.g. "正在获取 Fabric 版本…") rather than a bare spinner.</summary>
    private string CatalogLoadingMessage(InstallLoader? loader) => InstallFormat("CatalogLoading", ("source", loader switch
    {
        null => "Minecraft",
        InstallLoader.LegacyFabric => "Legacy Fabric",
        InstallLoader.FabricApi => "Fabric API",
        InstallLoader.Qsl => "QSL",
        InstallLoader value => value.ToString(),
    }));
    private void InitializeInstallCatalog()
    {
        foreach (JavaInstallSubpage page in JavaInstallSubpages)
        {
            _catalogHosts[page.PageKey] = _javaInstallEntities[page.PageKey == "JavaMinecraftPage" ? "JavaMinecraftVersions" : page.PageKey + "Rows"];
            var metric = LaunchInstallText.Metric("catalog");
            _shell.Renderer.RegisterVirtualLayout(_catalogHosts[page.PageKey], new(metric.MaxWidth!.Value, InstallRowHeight,
                metric.Spacing, RealizationLimit: (int)metric.MaxHeight!.Value, SupportsThemeMetrics: true));
            _shell.Renderer.TryGetVirtualLayoutMetrics(_catalogHosts[page.PageKey], out var currentMetrics);
            _installVirtualMetrics[page.PageKey] = currentMetrics;
            var status = AppendInstall(_javaInstallEntities[page.PageKey + "StatusSlot"], "LaunchInstallCatalogStatus.d.nxml", new()
            { ["key"] = page.PageKey + "Status", ["retryKey"] = page.PageKey + "Retry", ["message"] = InstallCopy("catalog.loading"), ["label"] = InstallCopy("catalog.retry"), ["visible"] = "true", ["loading"] = "true", ["enabled"] = "false" });
            _catalogStatus[page.PageKey] = status;
            var parking = _javaInstallEntities["JavaInstallRowParking"];
            var before = AppendInstall(parking, "LaunchInstallSpacer.d.nxml", new() { ["key"] = "CatalogBefore." + page.PageKey, ["height"] = "0" });
            var after = AppendInstall(parking, "LaunchInstallSpacer.d.nxml", new() { ["key"] = "CatalogAfter." + page.PageKey, ["height"] = "0" });
            _catalogSpacers[page.PageKey] = (before, after);
            _shell.Renderer.ProtectVirtualGeometry(before); _shell.Renderer.ProtectVirtualGeometry(after);
        }
    }
    private void RequestInstallCatalog(bool force = false)
    {
        if (ActiveCatalogLoader == InstallLoader.OptiFine && !_region.IsMainlandChina) return;
        if (force) _startupCatalogOffline = false;
        if (_installCatalogCommands is null || !_catalogHosts.ContainsKey(_activeJavaInstallPage)) return;
        InstallLoader? loader = ActiveCatalogLoader;
        string key = CurrentCatalogKey;
        if (!force && key == _catalogRequest) return;
        _catalogRequest = key;
        _locateCatalogSelection = true;
        _catalogRevision = -1;
        _catalogFirst = -1;
        if (!force && _catalogCache.ContainsKey(key)) return;
        if (!force && (_store.ReadAppliedValue(_installCatalogId) as InstallCatalogState)?.Catalogs
            .Any(item => item.Revision > 0 && item.Loader == loader && (loader is null || item.GameVersion == _selectedInstallVersion)) == true) return;
        _catalogCache.Remove(key);
        if (_installCatalogCommands.TryResolve(InstallCatalogRoutes.Read, out XsrCommandId id))
            _installCatalogTask = _installCatalogCommands.Dispatch(id, new InstallCatalogReadCommand(loader is null ? "" : _selectedInstallVersion, loader, force), cancellationToken: _lifetimeCancellation.Token).Completion;
    }
    private bool HandleInstallCatalogIntent(DesktopUiIntentEventArgs e)
    {
        if (_shell.Stage.Navigation.Current != _javaInstallPage) return false;
        if (e.Intent.Command == CatalogRetry)
        {
            RequestInstallCatalog(true);
            return true;
        }
        if (e.Intent.Command != CatalogSelect || !_catalogRows.TryGetValue(e.Intent.Source, out InstallCatalogVersion? version)) return false;
        if (ActiveCatalogLoader is null)
        {
            if (_editingInstall) return true;
            if (_installGameChosen && _selectedInstallVersion == version.Id)
            {
                _ = ReplaceDraft(new(false, version.Id, null, [], []));
                PrefetchInstallCatalog("");
                _shell.Renderer.SetTextInputValue(_javaInstallEntities["JavaInstallVersionInput"], "");
                _catalogRevision = -1;
                return true;
            }
            ChooseInstallGame(version.Id);
            _shell.Renderer.SetTextInputValue(_javaInstallEntities["JavaInstallVersionInput"], version.Id);
        }
        else
        {
            QueueCatalogBuildSelection(ActiveCatalogLoader, version.Id);
        }
        _catalogRevision = -1;
        return true;
    }
    internal static IReadOnlyList<InstallCatalogVersion> ReleasesFirst(IReadOnlyList<InstallCatalogVersion> versions) =>
        versions.All(version => version.Stable) ? versions : versions.OrderBy(version => version.Stable ? 0 : 1).ToArray();
    private void QueueCatalogBuildSelection(InstallLoader? loader, string version)
    {
        if (_installCatalogQueries is null || _installCatalogCommands is null
            || !_installCatalogQueries.TryResolve(InstallEligibilityContract.Query, out XsrQueryId queryRoute)
            || !_installCatalogCommands.TryResolve(MinecraftInstallDraftContract.Replace, out XsrCommandId replaceRoute)) return;
        var installed = _installEdit?.Selection;
        _ = QueueDraftUpdate(async () =>
        {
            var draft = InstallDraft;
            var query = new InstallEligibilityQuery(draft.Chosen ? draft.GameVersion : "",
                draft.Builds.Select(item => new InstallBuildSelection(item.Key, item.Value)).ToArray(), draft.PrimaryLoader,
                loader, [version], version, installed);
            var result = await _installCatalogQueries.QueryAsync<InstallEligibilityQuery, InstallEligibilityResult>(queryRoute,
                query, cancellationToken: _lifetimeCancellation.Token).ConfigureAwait(false);
            if (!result.IsSuccess) return XsrResult.Failure(result.Error!);
            if (result.Value!.Rejection is not null) return XsrResult.Success();
            var selected = result.Value;
            return await _installCatalogCommands.Dispatch(replaceRoute, new InstallDraftReplace(draft.Chosen, draft.GameVersion,
                selected.PrimaryLoader, selected.Selection,
                selected.Selection.Where(item => selected.Loaders.Any(fact => fact.Loader == item.Loader && fact.IsAddon)).Select(item => item.Loader).ToArray()),
                cancellationToken: _lifetimeCancellation.Token).Completion.ConfigureAwait(false);
        });
    }
    private InstallEligibilityResult? QueryInstallEligibility(InstallLoader? catalog = null, IReadOnlyList<string>? candidates = null, string? toggle = null)
    {
        _eligibilityQueryFailed = false;
        if (_installCatalogQueries is null || !_installCatalogQueries.TryResolve(InstallEligibilityContract.Query, out XsrQueryId id)) return null;
        var query = new InstallEligibilityQuery(_installGameChosen ? _selectedInstallVersion : "",
            Array.AsReadOnly(_selectedInstallBuilds.Select(pair => new InstallBuildSelection(pair.Key, pair.Value)).ToArray()),
            ParseInstallLoader(_selectedInstallLoader), catalog, candidates, toggle, _installEdit?.Selection);
        string key = InstallationEligibilityKey(query);
        Task<XsrResult<InstallEligibilityResult>> result;
        lock (_refreshGate)
        {
            if (!_eligibilityReads.TryGetValue(key, out result!))
            {
                if (_eligibilityReads.Count >= 32) _eligibilityReads.Clear();
                result = _installCatalogQueries.QueryAsync<InstallEligibilityQuery, InstallEligibilityResult>(id, query,
                    cancellationToken: _lifetimeCancellation.Token).AsTask();
                _eligibilityReads[key] = result; WakeAfterInstallationQuery(result);
            }
        }
        if (!new PendingQuery<InstallEligibilityResult>(result).TryRead(out var completed))
        { _eligibilityQueryFailed = result.IsCompleted; return null; }
        _eligibilityQueryFailed = !completed.IsSuccess;
        return completed.IsSuccess ? completed.Value : null;
    }
    private readonly Dictionary<string, Task<XsrResult<InstallEligibilityResult>>> _eligibilityReads = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _installationQueries = [];
    private bool _eligibilityQueryFailed;
    private int _installationQueryCompleted;
    private string InstallationEligibilityKey(InstallEligibilityQuery query)
    {
        static string Text(string? value) => value is null ? "-1:" : value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + value;
        static string Selections(IEnumerable<InstallBuildSelection>? values) => values is null ? "-1:"
            : string.Concat(values.Select(item => Text(item.Loader.ToString()) + Text(item.Version)));
        return Text((_store.ReadAppliedValue(_installCatalogId) as InstallCatalogState)?.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture))
            + Text(query.GameVersion) + Text(query.PrimaryLoader?.ToString()) + Text(query.Catalog?.ToString())
            + Text(query.ToggleVersion) + Text(Selections(query.Selection)) + Text(Selections(query.InstalledSelection))
            + Text(query.Candidates is null ? null : string.Concat(query.Candidates.Select(Text)));
    }
    private void WakeAfterInstallationQuery(Task task)
    {
        lock (_refreshGate) _installationQueries.Add(task);
        _ = task.ContinueWith(completed =>
        {
            if (completed.IsFaulted) _ = completed.Exception;
            lock (_refreshGate) _installationQueries.Remove(completed);
            Interlocked.Exchange(ref _installationQueryCompleted, 1);
            _projections.Signal();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    /// <summary>Summarises catalogue projection inputs for packaged validation failures; holds no user data.</summary>
    internal string DescribeInstallCatalogForValidation()
    {
        var state = _store.ReadAppliedValue(_installCatalogId) as InstallCatalogState;
        string catalogs = state is null ? "none" : string.Join(",", state.Catalogs.Select(item =>
            (item.Loader?.ToString() ?? "game") + ":" + item.Versions.Count + (item.Loading ? ":loading" : "") + (item.Error is null ? "" : ":error")));
        return "page=" + (_shell.Stage.Navigation.Current == _javaInstallPage) + " sub=" + _activeJavaInstallPage
            + " chosen=" + _installGameChosen + " edit=" + (_installEdit is not null) + " search=" + _catalogSearch.Length
            + " request=" + _catalogRequest + " cache=" + string.Join(",", _catalogCache.Keys)
            + " stateRev=" + (state?.Revision ?? -1) + " seenRev=" + _catalogStateRevision + " catalogs=" + catalogs
            + " task=" + _installCatalogTask.Status + " first=" + _catalogFirst + " count=" + _catalogCount
            + " filteredRev=" + _filteredRevision + " passes=" + ProjectionPasses;
    }
    private void ProjectInstallCatalog()
    {
        if (_shell.Stage.Navigation.Current != _javaInstallPage || _installCatalogCommands is null) return;
        XsrUiEntityId inputEntity = _javaInstallEntities["JavaInstallVersionInput"];
        XsrUiTextInput input = _shell.Tree.GetComponent<XsrUiTextInput>(inputEntity)!;
        ProjectInstallInputLabel();
        RequestInstallCatalog();
        var catalogState = _store.ReadAppliedValue(_installCatalogId) as InstallCatalogState;
        if (catalogState is not null && catalogState.Revision != _catalogStateRevision)
        {
            _catalogStateRevision = catalogState.Revision;
            UpdateJavaInstallSubpageVisibility();
            _catalogRevision = -1;
            foreach (string key in _catalogCache.Keys.ToArray())
            {
                var cached = _catalogCache[key];
                if (catalogState.Catalogs.Any(item => item.Loader == cached.Loader && item.GameVersion == cached.GameVersion && item.Revision > cached.Revision))
                    _catalogCache.Remove(key);
            }
        }
        string cacheKey = CurrentCatalogKey;
        InstallCatalogSnapshot? snapshot = _installEdit is { } edit && ActiveCatalogLoader is null
            ? new InstallCatalogSnapshot(1, "", null, [new(edit.GameVersion, LaunchInstallText.Raw("catalog.immutable"))], false)
            : _catalogCache.GetValueOrDefault(cacheKey);
        if (snapshot is null)
        {
            snapshot = (_store.ReadAppliedValue(_installCatalogId) as InstallCatalogState)?.Catalogs
                .FirstOrDefault(item => item.Loader == ActiveCatalogLoader && (item.Loader is null || item.GameVersion == _selectedInstallVersion));
            if (snapshot is null || snapshot.Loader != ActiveCatalogLoader
                || snapshot.Loader is not null && snapshot.GameVersion != _selectedInstallVersion) return;
            if (!snapshot.Loading && snapshot.Error is null)
            {
                if (_catalogCache.Count >= 24) _catalogCache.Clear();
                _catalogCache[cacheKey] = snapshot;
            }
        }
        if (_installEdit is not null && snapshot.Loader is { } selectedLoader
            && _selectedInstallBuilds.TryGetValue(selectedLoader, out string? selectedBuild)
            && !snapshot.Versions.Any(version => version.Id == selectedBuild))
            snapshot = snapshot with { Versions = new[] { new InstallCatalogVersion(selectedBuild, LaunchInstallText.Raw("catalog.installed")) }.Concat(snapshot.Versions).ToArray() };
        if (snapshot.Loader is null && _installEdit is null)
        {
            // Releases lead the game list so the first row is never a snapshot or pre-release;
            // the manifest's newest-first order is kept inside each group.
            if (!ReferenceEquals(_orderedGamesSource, snapshot.Versions))
            {
                _orderedGamesSource = snapshot.Versions;
                _orderedGames = ReleasesFirst(snapshot.Versions);
            }
            snapshot = snapshot with { Versions = _orderedGames };
        }
        if (!_catalogHosts.TryGetValue(_activeJavaInstallPage, out XsrUiEntityId host)) return;
        XsrUiScroll scroll = _shell.Tree.GetComponent<XsrUiScroll>(_javaInstallEntities[_activeJavaInstallPage])!;
        var virtualMetrics = ReadInstallVirtualMetrics(_activeJavaInstallPage, scroll);
        double rowHeight = virtualMetrics.ItemHeight, rowPitch = rowHeight + virtualMetrics.Spacing;
        string query = !_installGameChosen && snapshot.Loader is null ? input.ReadDraft().Trim() : "";
        if (query != _catalogSearch)
        {
            _catalogSearch = query; _filteredRevision = -1; _catalogRevision = -1;
            if (snapshot.Loader is null) scroll.OffsetY = 0;
        }
        if (snapshot.Loader is null && query.Length > 0)
        {
            if (_filteredRevision != snapshot.Revision)
            {
                _filteredGames = snapshot.Versions.Where(version => version.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
                _filteredRevision = snapshot.Revision;
            }
            snapshot = snapshot with { Versions = _filteredGames };
        }
        if (_locateCatalogSelection && !snapshot.Loading)
        {
            _locateCatalogSelection = false;
            string? selected = snapshot.Loader is null ? _installGameChosen ? _selectedInstallVersion : null
                : _selectedInstallBuilds.GetValueOrDefault(snapshot.Loader.Value);
            int selectedIndex = -1;
            if (selected is not null)
                for (int index = 0; index < snapshot.Versions.Count; index++)
                    if (snapshot.Versions[index].Id == selected) { selectedIndex = index; break; }
            if (selectedIndex >= 0)
            {
                _shell.Renderer.FinishScrollInertia(_javaInstallEntities[_activeJavaInstallPage]);
                scroll.OffsetY = Math.Max(0, selectedIndex * rowPitch - Math.Max(0, _shell.Renderer.Viewport.Height - InstallCenterInset) / 2);
                _catalogRevision = -1;
            }
        }
        int first = Math.Clamp((int)(Math.Max(0, scroll.OffsetY - rowHeight) / rowPitch) - InstallOverscan, 0, Math.Max(0, snapshot.Versions.Count - 1));
        int count = Math.Min(snapshot.Versions.Count - first, Math.Min(virtualMetrics.RealizationLimit, (int)Math.Ceiling(_shell.Renderer.Viewport.Height / rowPitch) + InstallExtraRows));
        if (snapshot.Revision == _catalogRevision && first == _catalogFirst && count == _catalogCount) return;
        _catalogRevision = snapshot.Revision; _catalogFirst = first; _catalogCount = count;
        // A fixed-height window bounds ECS/native controls independently of catalog length.
        // Keep overlapping rows alive, preserving focus and avoiding repeated entry animations.
        var window = snapshot.Versions.Skip(first).Take(count).ToArray();
        var wanted = window.Select(version => version.Id).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, XsrUiEntityId> retained = [];
        foreach (var child in _shell.Tree.Children(host).ToArray())
        {
            if (!_catalogRows.TryGetValue(child, out var old)) continue;
            if (wanted.Contains(old.Id)) retained[old.Id] = child;
            else { _catalogRows.Remove(child); RemoveInstall(child); }
        }
        var spacers = _catalogSpacers[_activeJavaInstallPage];
        var parking = _javaInstallEntities["JavaInstallRowParking"];
        List<XsrUiEntityId> order = [];
        ReloadInstall(spacers.Before, ("height", InstallNumber(first * rowPitch)));
        InstallDynamic.Move(spacers.Before, first > 0 ? host : parking);
        if (first > 0) order.Add(spacers.Before);
        var eligibility = QueryInstallEligibility(snapshot.Loader, window.Select(version => version.Id).ToArray());
        string message = snapshot.IsStale ? snapshot.Error ?? InstallCopy("catalog.stale")
            : snapshot.Loading ? _startupCatalogOffline ? InstallCopy("catalog.offline") : CatalogLoadingMessage(snapshot.Loader)
                : snapshot.Unsupported ?? (snapshot.Error is not null ? InstallCopy("catalog.failed") : snapshot.Versions.Count == 0
                    ? InstallCopy(query.Length > 0 ? "catalog.unmatched" : "catalog.empty")
                    : snapshot.Versions[0].Warning is not null ? InstallCopy("catalog.partial") : "");
        if (message.Length == 0 && snapshot.Loader is not null && snapshot.Versions.Count > 0)
            message = eligibility?.Builds.Values.Select(item => item.Notice).FirstOrDefault(notice => notice is not null) ?? "";
        ProjectInstallStatus(_activeJavaInstallPage, message, snapshot.Loading && !_startupCatalogOffline);
        foreach (var version in window)
        {
            string key = (snapshot.Loader is null ? "game:" : "loader:") + InstallIdentity(version.Id);
            bool selected = _installGameChosen && (snapshot.Loader is null ? version.Id == _selectedInstallVersion : _selectedInstallBuilds.GetValueOrDefault(snapshot.Loader.Value) == version.Id);
            string? conflict = snapshot.Loader is not null ? eligibility?.Builds.GetValueOrDefault(version.Id)?.Conflict : null;
            bool immutable = _editingInstall && snapshot.Loader is null;
            string detail = immutable ? InstallCopy("catalog.immutable") : conflict ?? (snapshot.Loader is not null ? version.Detail : InstallCopy(version.Stable ? "catalog.release" : "catalog.preview"));
            string label = InstallFormat(immutable ? "CatalogImmutable" : selected ? "CatalogDeselect" : "CatalogSelect", ("version", version.Id));
            string rowStyle = LaunchInstallText.Raw(selected ? "style.row-selected" : "style.row");
            string checkStyle = LaunchInstallText.Raw(selected ? "style.check-selected" : "style.check");
            if (!retained.TryGetValue(version.Id, out var row))
                row = AppendInstall(host, "LaunchInstallCatalogRow.d.nxml", new()
                {
                    ["height"] = InstallNumber(rowHeight),
                    ["width"] = InstallNumber(virtualMetrics.ItemWidth),
                    ["margin"] = InstallRowMargin(virtualMetrics.Spacing),
                    ["row"] = "CatalogRow:" + key,
                    ["check"] = "CatalogCheck:" + key,
                    ["name"] = "CatalogName:" + key,
                    ["detailKey"] = "CatalogDetail:" + key,
                    ["version"] = version.Id,
                    ["detail"] = detail,
                    ["label"] = label,
                    ["selected"] = InstallFlag(selected),
                    ["enabled"] = InstallFlag(!immutable && (selected || conflict is null)),
                    ["rowStyle"] = rowStyle,
                    ["checkStyle"] = checkStyle,
                });
            else ReloadInstall(row, ("height", InstallNumber(rowHeight)), ("width", InstallNumber(virtualMetrics.ItemWidth)),
                ("margin", InstallRowMargin(virtualMetrics.Spacing)), ("version", version.Id), ("detail", detail), ("label", label),
                ("selected", InstallFlag(selected)), ("enabled", InstallFlag(!immutable && (selected || conflict is null))),
                ("rowStyle", rowStyle), ("checkStyle", checkStyle));
            _shell.Renderer.ProtectVirtualGeometry(row);
            _catalogRows[row] = version;
            order.Add(row);
        }
        int remaining = snapshot.Versions.Count - first - count;
        ReloadInstall(spacers.After, ("height", InstallNumber(remaining * rowPitch)));
        InstallDynamic.Move(spacers.After, remaining > 0 ? host : parking);
        if (remaining > 0) order.Add(spacers.After);
        InstallDynamic.Reorder(host, order);
    }
}
