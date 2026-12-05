namespace Nexa.Desktop.Ui;

/// <summary>
/// Background launcher updates. Startup never waits for an update: the automatic check runs in
/// the background, and once an update is ready the user chooses to update now or when the
/// launcher next closes, including when it is hidden to the tray. Installations that need OS
/// authorization (system installs) are only started at the moment the user chose, so no
/// authorization prompt appears unexpectedly.
/// </summary>
internal sealed partial class SettingsPageController
{
    private enum AfterLauncherInstall { None, Restart, RestartInTray }

    private bool _backgroundUpdates;
    private bool _updateNeedsAuthorization;
    private Action? _restartInTrayForUpdate;
    private bool _backgroundUpdateCheck;
    private bool _backgroundOfferPending;
    private bool _backgroundInstall;
    private bool? _pendingUpdatePrompt;
    private string? _promptedUpdateVersion;
    private bool _updateOnClose;
    private int _hiddenToTray;
    private AfterLauncherInstall _afterLauncherInstall;

    /// <summary>The launcher update the user deferred to closing that is not installed yet; the
    /// host installs it after the window has closed.</summary>
    internal (string Version, string Channel)? PendingCloseUpdate =>
        _updateOnClose && !UpdateNeedsRestart && _updateOffer is { } offer && _updateOfferChannel is ("alpha" or "beta" or "stable")
            ? (offer.Version, _updateOfferChannel) : null;

    internal void ConfigureBackgroundUpdates(bool needsAuthorization, Action restartInTray)
    {
        _backgroundUpdates = true;
        _updateNeedsAuthorization = needsAuthorization;
        _restartInTrayForUpdate = restartInTray;
    }

    /// <summary>Called from the window thread when the user hides the launcher to the tray.</summary>
    internal void NotifyHiddenToTray()
    {
        if (!_updateOnClose) return;
        Interlocked.Exchange(ref _hiddenToTray, 1);
        WakeOnPlatformCompletion(Task.CompletedTask);
    }

    private void AdvanceBackgroundUpdate()
    {
        if (!_backgroundUpdates || _automaticUpdates is null || _instanceDirectory is not null) return;
        if (_backgroundOfferPending && _automaticStatus is not null && _automaticReading is null)
        {
            _backgroundOfferPending = false;
            OfferBackgroundUpdate();
        }
        if (_pendingUpdatePrompt is { } ready) PromptLauncherUpdate(ready);
        if (Interlocked.Exchange(ref _hiddenToTray, 0) == 1 && _updateOnClose) ApplyUpdateForTray();
    }

    private void OfferBackgroundUpdate()
    {
        if (_updateOffer is not { } offer || _automaticStatus?.CanInstall != true || _queuedLauncherUpdate is not null
            || _updateOfferChannel is not ("alpha" or "beta" or "stable")) return;
        if (UpdateNeedsRestart)
        {
            if (_automaticStatus.Version == offer.Version) PromptLauncherUpdate(ready: true);
            return;
        }
        if (AutomaticUpdateInProgress) { _backgroundInstall = true; return; }
        if (_updateNeedsAuthorization) PromptLauncherUpdate(ready: false);
        else { _backgroundInstall = true; BeginLauncherInstall(offer.Version, _updateOfferChannel); }
    }

    private void BeginLauncherInstall(string version, string channel)
    {
        if (_automaticUpdates is null || AutomaticUpdateInProgress) return;
        _automaticRecoveryAttempted = true;
        _automaticInstalling = _automaticUpdates.InstallAsync(version, channel, _updateStop.Token);
        WakeOnPlatformCompletion(_automaticInstalling);
        _updateStatus = CustomCopy("update.installing");
        if (_selected == "advanced") RefreshUpdateCard();
    }

    private void OnLauncherInstallFinished(bool succeeded)
    {
        var after = _afterLauncherInstall;
        bool background = _backgroundInstall;
        _afterLauncherInstall = AfterLauncherInstall.None;
        _backgroundInstall = false;
        if (!succeeded)
        {
            if (after != AfterLauncherInstall.None) _feedback.Error(CustomCopy("update.incomplete"));
            return;
        }
        if (!UpdateNeedsRestart) return;
        if (after == AfterLauncherInstall.Restart) _restartForUpdate?.Invoke();
        else if (after == AfterLauncherInstall.RestartInTray) _restartInTrayForUpdate?.Invoke();
        else if (background && !_updateOnClose) PromptLauncherUpdate(ready: true);
    }

    private void PromptLauncherUpdate(bool ready)
    {
        string? version = ready ? _automaticStatus?.Version : _updateOffer?.Version;
        if (version is null || _promptedUpdateVersion == version) { _pendingUpdatePrompt = null; return; }
        string title = CustomCopy(ready ? "update.prompt.ready-title" : "update.prompt.found-title");
        string message = CustomFormat(ready ? "UpdatePromptReady" : "UpdatePromptFound", new() { ["version"] = version });
        // Never displace another decision; retry on a later frame once it is answered.
        if (!_feedback.TryShowDecisionDialog("launcher.update.prompt", title, message, CustomCopy("update.prompt.now"),
            CustomCopy("update.prompt.on-close"), accepted => { if (accepted) UpdateLauncherNow(); else DeferUpdateToClose(); },
            out _, localizeMessage: false, localizeTitle: false))
        {
            _pendingUpdatePrompt = ready;
            return;
        }
        _pendingUpdatePrompt = null;
        _promptedUpdateVersion = version;
    }

    private void UpdateLauncherNow()
    {
        if (UpdateNeedsRestart) { _restartForUpdate?.Invoke(); return; }
        _afterLauncherInstall = AfterLauncherInstall.Restart;
        if (AutomaticUpdateInProgress) return;
        if (_updateOffer is { } offer && _updateOfferChannel is ("alpha" or "beta" or "stable"))
            BeginLauncherInstall(offer.Version, _updateOfferChannel);
        else _afterLauncherInstall = AfterLauncherInstall.None;
    }

    private void DeferUpdateToClose()
    {
        _updateOnClose = true;
        _feedback.Info(CustomCopy("update.prompt.deferred"));
    }

    private void ApplyUpdateForTray()
    {
        if (UpdateNeedsRestart) { _restartInTrayForUpdate?.Invoke(); return; }
        _afterLauncherInstall = AfterLauncherInstall.RestartInTray;
        if (AutomaticUpdateInProgress) return;
        if (_updateOffer is { } offer && _updateOfferChannel is ("alpha" or "beta" or "stable"))
            BeginLauncherInstall(offer.Version, _updateOfferChannel);
        else _afterLauncherInstall = AfterLauncherInstall.None;
    }
}
