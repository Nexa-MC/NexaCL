using Nexa.Desktop.Ui;
using Nexa.Services.Settings;
using Nexa.Services.Updates;
using Nexa.Xsr;
using Nexa.Xsr.Runtime;

namespace Nexa.Desktop.Tests;

internal static partial class Program
{
    private static void BackgroundUpdateInstallsSilentlyAndOffersRestart()
    {
        using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]));
        using var settings = new SettingsPageController(fixture.Shell, fixture.Intents, fixture.Foundation.Queries,
            fixture.Foundation.Commands, fixture.Store, fixture.Feedback);
        var update = new BackgroundUpdateControl();
        bool restart = false, trayRestart = false;
        settings.ConfigureUpdates(OfferingUpdateRouter(), new("2.0.0.alpha.6", "win-x64", "alpha"), _ => { }, update, () => restart = true);
        settings.ConfigureBackgroundUpdates(needsAuthorization: false, () => trayRestart = true);
        // Nothing waits at startup: the check, download and installation all happen in the background.
        var dialog = RenderUntilUpdatePrompt(fixture);
        AssertEqual(1, update.Installs);
        AssertEqual("新版本已准备好", dialog.Title);
        AssertTrue(dialog.Message.Contains("2.0.0.alpha.7", StringComparison.Ordinal));
        AssertFalse(restart);
        AssertTrue(fixture.Feedback.ResolveDialog(dialog.Id, true));
        AssertTrue(restart); AssertFalse(trayRestart);
    }

    private static void AuthorizedUpdateWaitsForChosenMomentIncludingTray()
    {
        using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]));
        using var settings = new SettingsPageController(fixture.Shell, fixture.Intents, fixture.Foundation.Queries,
            fixture.Foundation.Commands, fixture.Store, fixture.Feedback);
        var update = new BackgroundUpdateControl();
        bool restart = false, trayRestart = false;
        settings.ConfigureUpdates(OfferingUpdateRouter(), new("2.0.0.alpha.6", "win-x64", "alpha"), _ => { }, update, () => restart = true);
        settings.ConfigureBackgroundUpdates(needsAuthorization: true, () => trayRestart = true);
        var dialog = RenderUntilUpdatePrompt(fixture);
        // A system installation asks for authorization only at the moment the user chose.
        AssertEqual(0, update.Installs);
        AssertEqual("发现新版本", dialog.Title);
        AssertTrue(fixture.Feedback.ResolveDialog(dialog.Id, false));
        AssertEqual(("2.0.0.alpha.7", "alpha"), settings.PendingCloseUpdate);
        AssertEqual(0, update.Installs);
        settings.NotifyHiddenToTray();
        for (int frame = 0; frame < 20 && !trayRestart; frame++) { fixture.Shell.Render(new(1000, 900)); Thread.Sleep(10); }
        AssertEqual(1, update.Installs);
        AssertTrue(trayRestart); AssertFalse(restart);
        AssertTrue(settings.PendingCloseUpdate is null);
        AssertTrue(fixture.Feedback.Snapshot().Dialog is null);
    }

    private static XsrQueryRouter OfferingUpdateRouter()
    {
        var builder = new XsrQueryRouterBuilder();
        builder.Register<NexaUpdateQuery, NexaUpdateStatus>(NexaUpdateContract.Check, (_, _) => new(XsrResult.Success(new NexaUpdateStatus(
            new NexaUpdateOffer("2.0.0.alpha.7", "https://example.invalid/setup", "https://example.invalid/portable", "https://example.invalid/release")))));
        return builder.Build(new NoopDispatchObserver());
    }

    private static DesktopDialog RenderUntilUpdatePrompt(LaunchPageFixture fixture)
    {
        for (int frame = 0; frame < 50; frame++)
        {
            fixture.Shell.Render(new(1000, 900));
            if (fixture.Feedback.Snapshot().Dialog is { Key: "launcher.update.prompt" } dialog) return dialog;
            Thread.Sleep(10);
        }
        throw new InvalidOperationException("The background update prompt did not appear.");
    }

    private sealed class BackgroundUpdateControl : IAutomaticUpdateControl
    {
        private AutomaticUpdateStatus _status = new(null, null, "idle", true, false);
        internal int Installs { get; private set; }
        public Task<AutomaticUpdateStatus> ReadAsync(CancellationToken token) => Task.FromResult(_status);
        public Task<AutomaticUpdateStatus> InstallAsync(string version, string channel, CancellationToken token)
        {
            Installs++;
            _status = new(version, channel, "complete", true, true);
            return Task.FromResult(_status);
        }
        public Task<AutomaticUpdateStatus> RollbackAsync(CancellationToken token) => throw new InvalidOperationException();
        public void Restart() => throw new InvalidOperationException();
    }

    private static void UpdatePreferencesCheckOutsideSettingsAndRetireOldChannels()
    {
        using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]));
        using var settings = new SettingsPageController(fixture.Shell, fixture.Intents, fixture.Foundation.Queries,
            fixture.Foundation.Commands, fixture.Store, fixture.Feedback);
        fixture.Shell.Renderer.ReducedMotion = true;
        var builder = new XsrQueryRouterBuilder();
        List<(NexaUpdateQuery Query, CancellationToken Token, TaskCompletionSource<XsrResult<NexaUpdateStatus>> Completion)> calls = [];
        builder.Register<NexaUpdateQuery, NexaUpdateStatus>(NexaUpdateContract.Check, (query, token) =>
        {
            var completion = new TaskCompletionSource<XsrResult<NexaUpdateStatus>>(TaskCreationOptions.RunContinuationsAsynchronously);
            calls.Add((query, token, completion)); return new(completion.Task);
        });
        settings.ConfigureUpdates(builder.Build(new NoopDispatchObserver()), new("2.0.0.alpha.5", "win-x64", "alpha"), _ => { });
        fixture.Shell.Render(new(1000, 900));
        AssertEqual(1, calls.Count); AssertEqual("alpha", calls[0].Query.Channel);
        AssertFalse(fixture.Shell.Stage.Navigation.Current == settings.Page);
        AssertTrue(settings.PrepareInitialUpdateAsync(default).IsCompletedSuccessfully);
        AssertFalse(calls[0].Token.IsCancellationRequested);
        var policy = fixture.Foundation.Host.SettingsPolicy;
        AssertTrue(policy.Set(new("updates.channel", SettingsLayer.Global, new(SettingsOverrideMode.Custom, "beta"))).IsSuccess);
        fixture.Shell.Render(new(1000, 900)); AssertTrue(calls[0].Token.IsCancellationRequested);
        calls[0].Completion.SetResult(XsrResult.Success(new NexaUpdateStatus(new("2.0.0.alpha.6", "https://api.pcln.top/old", "https://api.pcln.top/old", "https://github.com/old"))));
        fixture.Shell.Stage.Navigation.Replace(settings.Page);
        var scene = fixture.Shell.Render(new(1000, 900));
        Emit(fixture.Intents, "ui.settings.section", FindByKey(fixture.Shell, scene, "SettingsNav.advanced").Entity);
        scene = fixture.Shell.Render(new(1000, 900));
        AssertFalse(Has("SettingsDownloadUpdate"));
        Emit(fixture.Intents, "ui.settings.update.check", FindByKey(fixture.Shell, scene, "SettingsCheckUpdate").Entity);
        fixture.Shell.Render(new(1000, 900)); AssertEqual(2, calls.Count); AssertEqual("beta", calls[1].Query.Channel);
        var visibleCheck = settings.PrepareInitialUpdateAsync(default);
        AssertFalse(visibleCheck.IsCompleted);
        calls[1].Completion.SetResult(XsrResult.Success(new NexaUpdateStatus(null)));
        visibleCheck.GetAwaiter().GetResult();
        fixture.Shell.Render(new(1000, 900)); fixture.Shell.Render(new(1000, 900)); AssertEqual(2, calls.Count);
        bool Has(string name)
        {
            bool found = false;
            fixture.Shell.Tree.Walk(settings.Page, entity => { found |= fixture.Shell.Tree.Name(entity) == name; return true; });
            return found;
        }
    }

    private static void DisabledStartupUpdatesKeepManualCheck()
    {
        using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]));
        AssertTrue(fixture.Foundation.Host.SettingsPolicy.Set(new("updates.auto-check", SettingsLayer.Global, new(SettingsOverrideMode.Custom, "false"))).IsSuccess);
        using var settings = new SettingsPageController(fixture.Shell, fixture.Intents, fixture.Foundation.Queries,
            fixture.Foundation.Commands, fixture.Store, fixture.Feedback);
        fixture.Shell.Renderer.ReducedMotion = true;
        int calls = 0; var builder = new XsrQueryRouterBuilder();
        builder.Register<NexaUpdateQuery, NexaUpdateStatus>(NexaUpdateContract.Check, (query, _) =>
        { calls++; AssertEqual("stable", query.Channel); return new(XsrResult.Success(new NexaUpdateStatus(null))); });
        settings.ConfigureUpdates(builder.Build(new NoopDispatchObserver()), new("2.0.0", "win-x64", "stable"), _ => { });
        fixture.Shell.Render(new(1000, 900)); AssertEqual(0, calls);
        fixture.Shell.Stage.Navigation.Replace(settings.Page);
        var scene = fixture.Shell.Render(new(1000, 900));
        Emit(fixture.Intents, "ui.settings.section", FindByKey(fixture.Shell, scene, "SettingsNav.advanced").Entity);
        scene = fixture.Shell.Render(new(1000, 900));
        Emit(fixture.Intents, "ui.settings.update.check", FindByKey(fixture.Shell, scene, "SettingsCheckUpdate").Entity);
        fixture.Shell.Render(new(1000, 900)); AssertEqual(1, calls);
    }
}
