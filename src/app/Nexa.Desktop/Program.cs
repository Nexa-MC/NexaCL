#if NEXA_NATIVE_SERVICES
using ProtectedLaunchProfilePort = Nexa.Native.Accounts.Client.NativeProfileStore;
#endif
using System.Reflection;
using Nexa.Desktop.Ui;
using Nexa.Services.Accounts;
using Nexa.Services.Capabilities;
using Nexa.Services.Composition;
using Nexa.Services.Files;
using Nexa.Services.Foundation;
using Nexa.Services.Logging;
using Nexa.Services.Minecraft;
using Nexa.Services.Settings;
using Nexa.Services.Setup;
using Nexa.Services.Themes;
using Nexa.Xsr;
using Nexa.Xsr.Renderer;
using Nexa.Xsr.Renderer.Backend.Avalonia;
using Nexa.Xsr.Runtime;
using Nexa.Xsr.State;

namespace Nexa.Desktop;

internal static partial class Program
{
    /// <summary>
    /// A WinExe process has a console handle only when launched from a terminal (or with
    /// redirected output); double-clicking the exe reports none.
    /// </summary>
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetConsoleWindow();

    private static string ResolveInformationalVersion() =>
#if NEXA_NATIVE_MODULE
        NativeUiBuildIdentity.ProductVersion ?? throw new InvalidOperationException("The native UI has no admitted product identity.");
#else
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
#endif

    /// <summary>The one version truth: informational version, channel, and semantic core.</summary>

    /// <summary>
    /// Merges runtime account configuration with the public client IDs embedded by publish.
    /// Runtime LittleSkin configuration remains authoritative so developers can override the
    /// packaged device-flow client without rebuilding the launcher.
    /// </summary>
    private static AccountOnboardingOptions ComposeAccountOnboardingOptions()
    {
        AccountOnboardingOptions fromEnvironment = AccountOnboardingOptions.FromEnvironment();
        return MergeAccountOnboardingOptions(
            fromEnvironment,
            ResolveEmbeddedSetting("NexaMicrosoftClientId"),
            ResolveEmbeddedSetting("NexaLittleSkinClientId"));
    }

    internal static AccountOnboardingOptions MergeAccountOnboardingOptions(
        AccountOnboardingOptions runtime,
        string? embeddedMicrosoftClientId,
        string? embeddedLittleSkinClientId)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        LittleSkinOAuthConfiguration? littleSkin = runtime.LittleSkin;
        if (littleSkin is null && !string.IsNullOrWhiteSpace(embeddedLittleSkinClientId))
        {
            littleSkin = new LittleSkinOAuthConfiguration(
                embeddedLittleSkinClientId.Trim(),
                string.Empty,
                new Uri(AccountOnboardingOptions.DeviceFlowRedirectUri));
        }

        return runtime with
        {
            MicrosoftClientId = !string.IsNullOrWhiteSpace(embeddedMicrosoftClientId)
                ? embeddedMicrosoftClientId.Trim()
                : runtime.MicrosoftClientId,
            LittleSkin = littleSkin,
        };
    }

    private static string? ResolveEmbeddedSetting(string key) =>
        typeof(Program).Assembly
            .GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value;

    private static Nexa.Services.Updates.LauncherBuildIdentity ResolveBuildInfo() =>
        Nexa.Services.Updates.LauncherBuildIdentity.Parse(ResolveInformationalVersion());

    // The Win32 clipboard (Avalonia's OLE implementation) requires an STA thread with COM
    // initialized; without this, every SetTextAsync fails with CO_E_NOTINITIALIZED.
    [STAThread]
    private static int Main(string[] args)
    {
        int runRoot = Array.IndexOf(args, "--run-root"), runInstance = Array.IndexOf(args, "--run-instance");
        if (runRoot >= 0 || runInstance >= 0)
        {
            if (runRoot < 0 || runInstance < 0 || runRoot + 1 >= args.Length || runInstance + 1 >= args.Length) return 2;
            try
            {
                string link = Nexa.Services.Minecraft.Management.InstanceLaunchScriptContract.Link(args[runRoot + 1], args[runInstance + 1]);
                args = args.Where((_, i) => i != runRoot && i != runRoot + 1 && i != runInstance && i != runInstance + 1).Append(link).ToArray();
            }
            catch (ArgumentException) { return 2; }
        }
        if (args is [Nexa.Platform.WindowsMemoryElevationPort.WorkerArgument, var memoryPipe, var memoryParent])
            return Nexa.Platform.WindowsMemoryElevationPort.RunWorkerAsync(memoryPipe, memoryParent).GetAwaiter().GetResult();
        if (args is ["--validate-resource-credentials"])
        {
            string? embedded = ResolveEmbeddedSetting("NexaCurseForgeApiKey");
            string? expected = Environment.GetEnvironmentVariable("NexaCurseForgeApiKey");
            if (string.IsNullOrWhiteSpace(embedded) || !string.IsNullOrEmpty(expected)
                && !string.Equals(embedded, expected, StringComparison.Ordinal))
            {
                Console.Error.WriteLine("The resource API credential was not embedded correctly during publish.");
                return 1;
            }
            Console.WriteLine("Embedded resource credential validation passed.");
            return 0;
        }
        if (args is [Nexa.Services.Minecraft.Process.MinecraftLaunchHookWorker.WorkerArgument])
            return Nexa.Services.Minecraft.Process.MinecraftLaunchHookWorker.RunWorkerAsync().GetAwaiter().GetResult();
        if (RedirectUpdatedLauncher(args)) return 0;
        if (args is [Nexa.Services.Processes.OwnedInstallerProcess.WorkerArgument])
            return Nexa.Services.Processes.OwnedInstallerProcess.RunWorkerAsync().GetAwaiter().GetResult();
        return AvaloniaUiStartupSession.RunApplicationOnMainThread(() => MainAsync(args));
    }

    private static async Task<int> MainAsync(string[] args)
    {
        DesktopCommandLineRequest commandLine = DesktopCommandLine.Parse(args);
        if (!commandLine.IsSuccess) { Console.Error.WriteLine(commandLine.Error); return 2; }
        if (commandLine.ListCommands)
        {
            UiLocalizationCatalog listingLanguage = new(); listingLanguage.SetLanguage("auto");
            Console.WriteLine(DesktopCommandLine.FormatListing(listingLanguage.Translate)); return 0;
        }
        if (commandLine.Command is { } requestedCommand)
            args = [.. args.Where(argument => !argument.StartsWith("nexacl:", StringComparison.OrdinalIgnoreCase)), "nexacl://" + requestedCommand.Id];
        LogService? log = null;
        FileLogSink? fileSink = null;
        DesktopSingleInstance? instance = null;
        AvaloniaUiStartupSession? startup = null;
        long bootstrapStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        double? mainToNativeSubmissionMs = null;
        bool guiStarted = false;
        string stage = "resolve_folders";
        int exitCode = 1;
        void OnUnhandled(object sender, UnhandledExceptionEventArgs e) => log?.Error(
            "Launcher", $"Unhandled exception terminating={e.IsTerminating} stage={stage}",
            e.ExceptionObject is Exception exception ? ExceptionDiagnostics.Describe(exception) : "Unknown exception object.");
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) =>
            log?.Error("Launcher", "Unobserved background task failure", ExceptionDiagnostics.Describe(e.Exception));
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            AppFolders folders = AppFolders.ResolveDefault();
            bool disableHardwareAcceleration = commandLine.SafeMode || HardwareAccelerationDisabled(folders.Root);
            bool validation = args.Contains("--validate-shell", StringComparer.OrdinalIgnoreCase)
                || args.Contains("--validate-setup", StringComparer.OrdinalIgnoreCase)
                || args.Contains("--validate-themes", StringComparer.OrdinalIgnoreCase);
            DesktopDestination destination = DesktopDestination.Activate;
            if (args.Contains("--install-theme", StringComparer.Ordinal)) destination = DesktopDestination.ThemeImport;
            else if (args.Contains("--install-modpack", StringComparer.Ordinal)) destination = DesktopDestination.Install;
            if (args.FirstOrDefault(argument => argument.StartsWith("nexacl:", StringComparison.OrdinalIgnoreCase)) is { } uri
                && !DesktopActivation.TryParse(uri, out destination))
            {
                Console.Error.WriteLine(ProductPresentationText.Raw("program.copy.8de8cefc0a298f58"));
                return 2;
            }
            if (!validation && (commandLine.SafeMode || SingleInstanceEnabled(folders.Root)))
            {
                string? activationFile = destination is DesktopDestination.Extension or DesktopDestination.RunInstance
                    ? args.First(argument => DesktopActivation.TryPayload(destination, argument, out _))
                    : args.FirstOrDefault(argument => DesktopActivation.TryFile(argument, out _));
                instance = await DesktopSingleInstance.AcquireAsync(Path.GetDirectoryName(LauncherStorageLocation.LocatorPath)!, destination, activationFile, forwardActivation: !commandLine.SafeMode).ConfigureAwait(false);
                if (instance is null)
                {
                    if (commandLine.SafeMode)
                    { Console.Error.WriteLine(ProductPresentationText.Raw("program.copy.c80dc9812e19a301")); exitCode = 2; return 2; }
                    exitCode = 0; return 0;
                }
            }
            if (!validation)
            {
                UiLocalizationCatalog startupLanguage = new();
                startupLanguage.SetLanguage("auto");
                startup = await AvaloniaUiStartupSession.StartWithAppearanceAsync(args, disableHardwareAcceleration,
                    ReadStartupAppearance(folders.Root, commandLine.SafeMode), localize: startupLanguage.Translate).ConfigureAwait(false);
                mainToNativeSubmissionMs = System.Diagnostics.Stopwatch.GetElapsedTime(bootstrapStarted).TotalMilliseconds;
            }
            bool locationLocked = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NEXA_DATA_DIR")
                ?? Environment.GetEnvironmentVariable("PCL_NEXA_DATA_DIR"));
            stage = "complete_storage_transaction";
            startup?.ReportStage(ProductPresentationText.Raw("program.copy.2a15327eaf386e37"));
            // Recover before opening logs, settings or any other root consumer. Await here,
            // before ApplicationSession starts its STA thread: the GUI bootstrap must not
            // resume on a thread-pool thread after asynchronous file copying.
            var storageStartup = await StoragePreferencesService.CompletePendingMigrationAsync(
                folders.Root, LauncherStorageLocation.LocatorPath, locationLocked, startup?.CancellationToken ?? default).ConfigureAwait(false);
            startup?.CancellationToken.ThrowIfCancellationRequested();
            if (storageStartup.IsSuccess) folders = AppFolders.ResolveDefault();
            else
            {
                try { Console.Error.WriteLine(ProductPresentationText.Raw("program.copy.9da908e4aee4f152") + storageStartup.Error?.Message); }
                catch (IOException) { }
            }
            stage = "initialize_session_log";
            fileSink = TryCreateSessionLog(folders.ResolveSafePath(FolderNames.Logs, string.Empty));
            WriteBootstrapLog(fileSink, LogLevel.Info, $"Launcher process started pid={Environment.ProcessId} version={ResolveInformationalVersion()}");
            startup?.SetAppearance(ReadStartupAppearance(folders.Root, commandLine.SafeMode));
            while (true)
            {
                try
                {
                    exitCode = await Nexa.Platform.ApplicationSession.RunAsync(() => RunAsync(args, logging =>
                        {
                            log = logging;
                            if (startup?.FirstRenderElapsed is { } firstRender)
                                logging.Info("Startup", FormattableString.Invariant($"first_native_render_submission_ms={firstRender.TotalMilliseconds:F2} main_to_native_submission_ms={mainToNativeSubmissionMs:F2}"));
                        },
                        fileSink, value =>
                        {
                            stage = value;
                            if (value is "gui_lifetime" or "first_run_lifetime") guiStarted = true;
                            if (!guiStarted) startup?.CancellationToken.ThrowIfCancellationRequested();
                            startup?.ReportStage(value switch
                            {
                                "compose_foundation" => ProductPresentationText.Raw("program.copy.ffbfa39d1010a2b3"),
                                "compose_shell" => ProductPresentationText.Raw("program.copy.03c8857c0a71ff98"),
                                "first_run" => ProductPresentationText.Raw("program.copy.9718208b72d73e5d"),
                                "startup_local_instances" => ProductPresentationText.Raw("program.copy.9b97822516a0690f"),
                                "startup_local_recovery" => ProductPresentationText.Raw("program.copy.23e6560bf2f0d85d"),
                                "startup_sidecar_discovery" => ProductPresentationText.Raw("program.copy.01e941901cfd7290"),
                                "startup_settings_metadata" => ProductPresentationText.Raw("program.copy.32a162050e8284cc"),
                                "startup_initial_policies" or "network_cost_loading" => ProductPresentationText.Raw("program.copy.2d8b46a92c6064d6"),
                                "startup_hidden_native_shell" or "startup_first_run_native_shell" => ProductPresentationText.Raw("program.copy.a091eff3f907eb94"),
                                "startup_controller_projection" or "startup_final_layout" => ProductPresentationText.Raw("program.copy.97445695454f73be"),
                                "startup_destination_facts" => ProductPresentationText.Raw("program.copy.abff81701ef3aae3"),
                                "startup_install_catalog" => ProductPresentationText.Raw("program.copy.ad6af4b84e5a332e"),
                                "startup_resource_catalog" => ProductPresentationText.Raw("program.copy.ca69b5ddc439a203"),
                                "startup_update_preferences" => ProductPresentationText.Raw("program.copy.e4219ee996f8b46a"),
                                "startup_update_discovery" => ProductPresentationText.Raw("program.copy.9e3c76d5453e563b"),
                                "startup_native_fonts_media_icons" or "startup_first_run_scene" => ProductPresentationText.Raw("program.copy.f73e91c015c68a99"),
                                "startup_ready" or "startup_first_run_ready" => ProductPresentationText.Raw("program.copy.63c66119bd081130"),
                                "gui_lifetime" => ProductPresentationText.Raw("program.copy.997cb4f867a376f8"),
                                _ => ProductPresentationText.Raw("program.copy.a6300dab1fd19a8d")
                            });
                        }, folders, locationLocked, storageStartup.Error, instance, disableHardwareAcceleration, startup)).ConfigureAwait(false);
                    return exitCode;
                }
                catch (Exception exception) when (startup is not null && !guiStarted
                    && exception is not OperationCanceledException and not OutOfMemoryException and not AccessViolationException)
                {
                    log?.Error("Startup", "Initialization failed at " + stage, ExceptionDiagnostics.Describe(exception));
                    string? failureLog = await FlushStartupFailureAsync(fileSink, stage, exception).ConfigureAwait(false);
                    startup.SetFailureLog(failureLog);
                    try { Console.Error.WriteLine(ProductPresentationText.Raw("program.copy.dc386abc36210cac") + LogRedactor.Redact(ExceptionDiagnostics.Describe(exception))); }
                    catch (IOException) { }
                    bool retry = await startup.WaitForRetryAsync(ProductPresentationText.Raw("program.copy.46040f17634f4218")).ConfigureAwait(false);
                    if (!retry) { exitCode = 1; return exitCode; }
                    log?.Dispose(); log = null;
                    stage = "retry_initialization";
                    WriteBootstrapLog(fileSink, LogLevel.Info, "Retrying launcher initialization.");
                }
            }
        }
        catch (OperationCanceledException) when (startup?.CancellationToken.IsCancellationRequested == true)
        {
            exitCode = 0;
            return 0;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
        {
            string message = $"Launcher session failed stage={stage}";
            string detail = ExceptionDiagnostics.Describe(exception);
            log?.Error("Launcher", message, detail);
            if (fileSink is null)
            {
                // The selected root/storage transaction may fail before normal logging.
                // Keep its failure in a separate per-user bootstrap log when possible.
                fileSink = TryCreateSessionLog(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nexa", "startup-logs"));
            }
            string? failureLog = await FlushStartupFailureAsync(fileSink, stage, exception).ConfigureAwait(false);
            // A directory/bootstrap failure may precede the host logger entirely.
            try { Console.Error.WriteLine($"{message}{Environment.NewLine}{detail}"); } catch (IOException) { }
            if (startup is not null && !startup.Completion.IsCompleted)
            {
                startup.SetFailureLog(failureLog);
                startup.ReportFailure(ProductPresentationText.Raw("program.copy.6b2d855107bbf8f9"));
                await startup.Completion.ConfigureAwait(false);
            }
            return 1;
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            if (startup?.ShellReadyElapsed is { } shellReady)
                log?.Info("Startup", FormattableString.Invariant($"shell_handoff_ms={shellReady.TotalMilliseconds:F2}"));
            log?.Info("Launcher", $"Session ended pid={Environment.ProcessId} exit_code={exitCode} last_stage={stage}");
            WriteBootstrapLog(fileSink, LogLevel.Info, $"Launcher process ended pid={Environment.ProcessId} exit_code={exitCode} last_stage={stage}");
            log?.Dispose();
            if (fileSink is not null) await fileSink.DisposeAsync().ConfigureAwait(false);
            if (startup is not null) await startup.DisposeAsync().ConfigureAwait(false);
            if (instance is not null) await instance.DisposeAsync().ConfigureAwait(false);
            if (exitCode == 0) _restartAfterExit?.Invoke();
        }
    }

    private static async Task<int> RunAsync(string[] args, Action<LogService> onLogReady, FileLogSink? sink,
        Action<string> setStage, AppFolders folders, bool locationLocked, Nexa.Xsr.XsrError? storageStartupError,
        DesktopSingleInstance? instance, bool disableHardwareAcceleration, AvaloniaUiStartupSession? startup)
    {
        // Composition root: the two-phase foundation composition. Phase one declares every
        // foundation module's state into one shared builder; phase two builds the store once
        // and constructs the services over it. Trim analysis therefore sees the real
        // foundation call graph, not an empty shell.
        var setup = new FirstRunService(folders.Root, LauncherStorageLocation.LocatorPath, locationLocked, ResolveInformationalVersion());
        bool validateSetup = args.Contains("--validate-setup", StringComparer.OrdinalIgnoreCase);
        // A failed queued move needs the source-root Settings UI so the user can cancel it.
        if (validateSetup || (storageStartupError is null
            && !args.Contains("--validate-shell", StringComparer.OrdinalIgnoreCase)
            && !args.Contains("--validate-themes", StringComparer.OrdinalIgnoreCase) && setup.Read().Required))
        {
            // Updates never block startup; the main shell checks in the background after setup.
            setStage("first_run");
            return await RunFirstRunAsync(args, setup, validateSetup, instance, disableHardwareAcceleration, startup, setStage).ConfigureAwait(false);
        }
        bool safeMode = args.Contains("--safe-mode", StringComparer.OrdinalIgnoreCase);
        string logDirectory = sink is null ? folders.ResolveSafePath(FolderNames.Logs, string.Empty) : Path.GetDirectoryName(sink.FilePath)!;
        setStage("ensure_settings_folder");
        string settingsFolder = folders.EnsureFolder(FolderNames.Settings);
        setStage("ensure_profiles_folder");
        string profilesFolder = folders.EnsureFolder(FolderNames.Profiles);
        string minecraftRootDirectory = new DefaultMinecraftRootProvider().ResolveRoot();
        string javaRuntimeRootDirectory = Path.Combine(minecraftRootDirectory, "runtime");

        setStage("declare_host_state");
        SettingsSchema settingsSchema = LauncherDefaults.CreateSchema();
        // This context exists before the host store is built. Its observer is therefore the
        // production publication path, and PXML later loads into the very same render tree.
        XsrUiRuntimeContext uiRuntime = new();
        DesktopUiIntentSink uiIntents = new();

        // The operation log rides the same store observation as the render bridge: command,
        // query, state, event, scheduler, and lifecycle telemetry flow into LogService through
        // one composition-root wiring, with the logging domain excluded to prevent recursion.
        XsrOperationLog operationLog = new();
        RuntimeTraceSession runtimeTraces = new();
        IXsrDispatchObserver dispatchObservation = RuntimeTraceSession.Combine(operationLog.Dispatch, runtimeTraces);
        XsrCompositeStateObserver stateObservation = new(uiRuntime.StateBridge, RuntimeTraceSession.Combine(operationLog.State, runtimeTraces));
        Nexa.Services.Updates.LauncherBuildIdentity buildInfo = ResolveBuildInfo();
        string channel = buildInfo.Channel;
        bool consoleAttached = Console.IsOutputRedirected
            || (OperatingSystem.IsWindows() && GetConsoleWindow() != IntPtr.Zero);
        setStage("compose_foundation");
        await using FoundationHost host = FoundationComposer.ComposeWithJavaRuntimeRootAndCacheDirectory(
            new LauncherSettingsJsonPort(System.IO.Path.Combine(settingsFolder, "settings.json"), settingsSchema),
            settingsSchema,
            new ProtectedLaunchProfilePort(System.IO.Path.Combine(profilesFolder, "profiles.json")),
            observer: stateObservation,
            declareHostState: LaunchPageState.DeclareState,
            minecraftRootDirectory: minecraftRootDirectory,
            javaRuntimeRootDirectory: javaRuntimeRootDirectory,
            cacheDirectory: Path.Combine(folders.Root, "cache"),
            configureLogging: logging =>
            {
                if (consoleAttached || buildInfo.DiagnosticsRequired) logging.MaximumLevel = LogLevel.RealTime;
                if (consoleAttached) logging.AddSink(new ConsoleLogSink());
                if (sink is not null) logging.AddSink(sink);
                onLogReady(logging);
                operationLog.Attach(logging);
                logging.Info("Launcher", $"Session started pid={Environment.ProcessId} version={ResolveInformationalVersion()} channel={channel} level={logging.MaximumLevel} runtime={Environment.Version} os={System.Runtime.InteropServices.RuntimeInformation.OSDescription} arch={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
                logging.Info("Launcher", "Foundation composition started; loading persisted profiles and settings.");
            });
        if (storageStartupError is not null)
            host.Logging.Warn("Storage", "Startup storage recovery was not completed; retaining the source data root: " + storageStartupError.Message);
        await using var accountServiceLifetime = host.Accounts;
        using var telemetryLifetime = host.Telemetry;
#if NEXA_NATIVE_SERVICES
        await using var networking = new LauncherNetworkRuntime(host, settingsFolder, buildInfo, SidecarStartup.ReadReleaseKey());
        await networking.Initialization.ConfigureAwait(false);
#else
        await using var networking = new LauncherNetworkRuntime(host, settingsFolder, buildInfo);
#endif
        HttpClient updateHttp = networking.Http;
        string updateRid = networking.RuntimeId;
        string updateChannel = buildInfo.UpdateChannel;
        var rollouts = networking.Rollouts;
        var updateService = networking.Updates;
        var updateQueries = networking.Queries;
#if NEXA_NATIVE_SERVICES
        var automaticUpdate = await CreateNativeUpdateControlAsync(updateService, buildInfo.ProductVersion, updateRid).ConfigureAwait(false);
#else
        var automaticUpdate = CreateUpdateControl(updateHttp, buildInfo.ProductVersion, updateRid);
#endif
        // Launcher updates are checked in the background after the window is shown (see
        // SettingsPageController.UpdatePrompt); startup never waits for the network.
        host.Accounts.ConfigureRegionalPolicy(Nexa.Services.RegionalPolicy.Current);
        DesktopFunctionPatches functionPatches = new();
        DesktopSidecarSignals sidecarSignals = new();
        DesktopSidecarUiPatches sidecarUi = new(host.StateStore);
        DesktopSidecarNxml sidecarNxml = new(host.StateStore);
        using DesktopSidecarConfirmation sidecarConfirmation = new();
        using var sidecarUpdateHttp = host.CreateHttpClient();
#if NEXA_NATIVE_SERVICES
        await using var sidecarUpdates = SidecarStartup.CreateUpdater(sidecarUpdateHttp, folders.Root, buildInfo.ProductVersion);
#else
        using var sidecarUpdates = SidecarStartup.CreateUpdater(sidecarUpdateHttp, folders.Root, buildInfo.ProductVersion);
#endif
        var sidecarOverrides = await SidecarStartup.ResolveUpdatesAsync(sidecarUpdates, host.Logging).ConfigureAwait(false);
        SidecarSupervisor? admittedSidecars = null;
        // Native Sidecars are publisher-verified processes. Grant the general domain API only
        // to their current active session; guest admission/permissions belong to each Sidecar.
        bool AuthorizeHost(Nexa.Xsr.Runtime.SidecarHostCaller caller, string _) =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId;
        var sidecarBusiness = new Nexa.Services.Composition.Sidecars.SidecarBusinessApi(AuthorizeHost);
        var sidecarEffects = new Nexa.Services.Composition.Sidecars.SidecarEffectsApi(AuthorizeHost);
        var sidecarPresentation = new Nexa.Services.Composition.Sidecars.SidecarPresentationApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation);
        var sidecarViewState = new Nexa.Services.Composition.Sidecars.SidecarViewStateApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation);
        var sidecarViewReconcile = new Nexa.Services.Composition.Sidecars.SidecarViewReconcileApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation);
        var sidecarPages = new Nexa.Services.Composition.Sidecars.SidecarPageControlApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation,
            sidecarNxml.ReadPagesAsync, sidecarNxml.ChangePageAsync);
        var sidecarShortcuts = new Nexa.Services.Composition.Sidecars.SidecarShortcutControlApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation, sidecarNxml.ReplaceShortcutsAsync);
        await using var sidecarHttpPool = new Nexa.Services.Composition.Sidecars.SidecarHttpPool(host.CreateHttpClient(allowAutoRedirect: false));
        var sidecarHttp = new Nexa.Services.Composition.Sidecars.SidecarHttpApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation, sidecarHttpPool);
        await using var sidecarPeerPool = new Nexa.Services.Composition.Sidecars.SidecarPeerPool();
        var sidecarPeers = new Nexa.Services.Composition.Sidecars.SidecarPeerApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation, sidecarPeerPool,
            package => admittedSidecars is not null && admittedSidecars.TryGetSession(package, out var target) ? target : null);
        var sidecarRasters = new Nexa.Services.Composition.Sidecars.SidecarRasterControlApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation, sidecarNxml.RasterActions);
        var sidecarDecisions = new Nexa.Services.Composition.Sidecars.SidecarConfirmationApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation, sidecarConfirmation.AskAsync);
        var sidecarDialogs = new Nexa.Services.Composition.Sidecars.SidecarDialogControlApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation,
            sidecarNxml.ReadDialogsAsync, sidecarNxml.ChangeDialogAsync);
        using var sidecarContext = new Nexa.Services.Composition.Sidecars.SidecarContextApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation, ResolveInformationalVersion(), folders.Root);
        using var sidecarClipboard = new Nexa.Services.Composition.Sidecars.SidecarClipboardApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation);
        using var sidecarFilePicker = new Nexa.Services.Composition.Sidecars.SidecarFilePickerApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation);
        using var sidecarNotifications = new Nexa.Services.Composition.Sidecars.SidecarNotificationsApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation);
        using var sidecarShell = new Nexa.Services.Composition.Sidecars.SidecarShellApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation);
        using var sidecarThemeOptions = new Nexa.Services.Composition.Sidecars.SidecarThemeOptionsApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation);
        await using var sidecarThemeActivation = new Nexa.Services.Composition.Sidecars.SidecarThemeActivationApi(caller =>
            admittedSidecars is not null && admittedSidecars.TryGetSession(caller.PackageName, out var active)
                && active!.SessionId == caller.SessionId ? active : null, dispatchObservation,
            error => host.Logging.Warn("Themes", error.Message));
        sidecarBusiness.BindState(host.StateStore);
        await using var sidecars = SidecarStartup.Create(host.Logging, functionPatches.Admission, sidecarSignals.Admission, sidecarUi.Admission, sidecarUi.ModuleAdmission, sidecarNxml.Runtime, sidecarOverrides, new Nexa.Xsr.Runtime.SidecarHostRequestRouter(sidecarBusiness.Routes.Concat(sidecarEffects.Routes).Concat(sidecarPresentation.Routes).Concat(sidecarViewState.Routes).Concat(sidecarViewReconcile.Routes).Concat(sidecarPages.Routes).Concat(sidecarShortcuts.Routes).Concat(sidecarRasters.Routes).Concat(sidecarHttp.Routes).Concat(sidecarPeers.Routes).Concat(sidecarDialogs.Routes).Concat(sidecarDecisions.Routes).Concat(sidecarShell.Routes).Concat(sidecarThemeOptions.Routes).Concat(sidecarThemeActivation.Routes).Concat(sidecarNotifications.Routes).Concat(sidecarFilePicker.Routes).Concat(sidecarClipboard.Routes).Concat(sidecarContext.Routes)));
        admittedSidecars = sidecars;
        await using var sidecarNetwork = new DesktopSidecarNetwork(sidecars, host.StateStore);
        SidecarHostApi sidecarApi = new(sidecars, dispatchObservation);
        await using var sidecarLifetime = SidecarStartup.StartLifetime(sidecars, host.Logging, !safeMode);
        // The session lifecycle narrates startup/shutdown milestones at Info: every subsystem
        // the composition root brings up (and later stops) is a phase on one shared timeline.
        XsrLifecycle session = new("LauncherSession", RuntimeTraceSession.Combine(operationLog.Lifecycle, runtimeTraces));
        session.Enter(XsrLifecyclePhase.Starting);
        host.Logging.Info("Launcher", "Foundation composition completed; registering runtime routes.");
        setStage("compose_runtimes");
        uiIntents.IntentReceived += (_, e) => operationLog.WriteIntent(e.Intent.Command, e.Intent.CorrelationId);
        bool StorageIdleExcept(string? taskPrefix) => !host.Tasks.ReadEntries().Any(entry => !entry.IsTerminal
                    && (taskPrefix is null || !entry.TaskId.StartsWith(taskPrefix, StringComparison.Ordinal)))
                && !host.StateStore.ReadCollection<Nexa.Services.Minecraft.Process.MinecraftProcessSnapshot>(
                    host.StateStore.Resolve(Nexa.Services.Minecraft.Process.MinecraftProcessStateComposition.SessionsKey)).Items
                    .Any(process => process.State is Nexa.Services.Minecraft.Process.MinecraftProcessState.Created or Nexa.Services.Minecraft.Process.MinecraftProcessState.Running)
                && host.StateStore.ReadAppliedValue(host.StateStore.Resolve(Nexa.Services.Minecraft.Launch.MinecraftLaunchProgressState.SnapshotKey))
                    is not Nexa.Services.Minecraft.Launch.MinecraftLaunchProgressSnapshot { Active: true, IsLaunched: false };
        bool StorageIdle() => StorageIdleExcept(null);
        bool LauncherMigrationIdle() => StorageIdleExcept(LauncherMigrationRuntime.TaskPrefix);
        using var storagePreferences = new StoragePreferencesService(folders, LauncherStorageLocation.LocatorPath, locationLocked, StorageIdle, host.Tasks);
        var contentBackups = new ContentBackupService(Path.Combine(folders.Root, "content-backups"), StorageIdle)
        {
            CloneFile = Nexa.Platform.PlatformFileClone.TryClone,
            CaptureSnapshot = async (source, storage, token) =>
            {
                var snapshot = await Nexa.Platform.PlatformDirectorySnapshot.TryCaptureAsync(source, storage, token).ConfigureAwait(false);
                return snapshot is null ? null : new ContentCaptureSnapshot(snapshot.SourceDirectory, snapshot);
            },
            ReadConfiguredKeepCount = () =>
            {
                var policy = host.SettingsPolicy.Read(new());
                if (!policy.IsSuccess) throw new IOException(ProductPresentationText.Raw("program.copy.f0c793585316e786"));
                var keepCount = policy.Value!.Values.Single(item => item.Key == "storage.backup-keep-count");
                if (keepCount.ValidationError is not null) throw new IOException(ProductPresentationText.Raw("program.copy.2f29ce2f40c27582"));
                return int.Parse(keepCount.Value.Value!, System.Globalization.CultureInfo.InvariantCulture);
            },
        };
        var legacyMigration = new LegacyMigrationService(StorageIdle);
        Nexa.Services.Minecraft.Install.IMinecraftInstallationPort? migrationInstaller = null;
        IMinecraftLibraryPort? migrationLibrary = null;
        using var launcherMigration = LauncherMigrationRuntime.CreateService((request, token) => LauncherMigrationRuntime.InstallAsync(
            migrationInstaller ?? throw new InvalidOperationException("游戏安装服务尚未就绪。"), request, token), LauncherMigrationIdle
#if NEXA_NATIVE_SERVICES
            , () => host.NativeMinecraft
#endif
            );
        IAsyncDisposable? launcherMigrationLifetime = null;
        await using var diagnosticHistory = new DurableDiagnosticHistorySink(Path.Combine(folders.Root, "diagnostic-history"));
        host.Logging.AddSink(diagnosticHistory);
        await using var backupMaintenance = new ContentBackupMaintenanceSession(contentBackups, host.Logging);
        using var diagnosticAiHttp = host.CreateHttpClient();
        var diagnosticAi = new DiagnosticAiService(diagnosticAiHttp)
        {
            IsEnabled = () =>
            {
                var policy = host.SettingsPolicy.Read(new());
                return policy.IsSuccess && policy.Value!.Values.Single(item => item.Key == "diagnostics.ai.enabled") is { ValidationError: null, Value.Value: "true" };
            },
        };
#if !NEXA_NATIVE_SERVICES
        var launchDiagnostics = new Nexa.Services.Minecraft.Launch.MinecraftLaunchPlanDiagnostics();
#endif
        DesktopThemeSession? watchedThemes = null;
        using var themeService = new ThemePackageService(folders.Root,
            Path.Combine(AppContext.BaseDirectory, "Themes", "BuiltIn"), DesktopThemeSession.SupportedCapabilities(),
            snapshot => watchedThemes?.NotifyWatch(snapshot));
#if NEXA_NATIVE_SERVICES
        host.NativeMinecraft.AttachManagementHost(AvaloniaUiScreenshotCodec.Crop, async (path, token) =>
        {
            await contentBackups.CaptureAsync(path, Path.GetFileName(path),
                new HashSet<string>(StringComparer.Ordinal) { "session.lock", ".nexa-world-readonly" }, token).ConfigureAwait(false);
        }, new WorldSnapshotCasStore(contentBackups));
#endif
        await using var memoryOptimization = new MemoryOptimizationRuntime(host);
        memoryOptimization.Start();
        FoundationRuntime runtime = FoundationRuntimeComposer.ComposeWithStorageAndMedia(host, storagePreferences, AvaloniaUiScreenshotCodec.Crop, dispatchObservation,
            configureRoutes: (commands, queries) =>
            {
                memoryOptimization.Register(commands);
                runtimeTraces.Register(queries);
                ThemesRuntime.Register(queries, commands, themeService);
#if NEXA_NATIVE_SERVICES
                MinecraftLaunchDiagnosticsRuntime.Register(queries, host.NativeMinecraft);
#else
                MinecraftLaunchDiagnosticsRuntime.Register(queries, launchDiagnostics);
#endif
                ContentWorkspaceRuntime.Register(commands, queries, contentBackups, legacyMigration, diagnosticHistory, diagnosticAi);
                launcherMigrationLifetime = LauncherMigrationRuntime.Register(commands, queries, launcherMigration, host.Tasks, receipt =>
                    migrationLibrary is not null && host.StateStore.Read<MinecraftLibrarySnapshot>(
                        host.StateStore.Resolve(MinecraftLibraryContract.StateKey)).Value!.Directories.Any(directory =>
                            !receipt.Instances.Any(instance => Nexa.Core.PathIdentity.Comparer.Equals(
                                instance.MinecraftRootDirectory, directory.Path))));
#if !NEXA_NATIVE_SERVICES
                WorldSnapshotRuntime.Register(commands, queries, host.StateStore, contentBackups, OperatingSystem.IsMacOS() ? AvaloniaUiWorldEditLease.Acquire : null);
#endif
            },
            captureWorld: async (path, token) =>
            {
                await contentBackups.CaptureAsync(path, Path.GetFileName(path),
                new HashSet<string>(StringComparer.Ordinal) { "session.lock", ".nexa-world-readonly" }, token).ConfigureAwait(false);
            },
            acquireWorldSessionLock: OperatingSystem.IsMacOS() ? AvaloniaUiWorldEditLease.Acquire : null);
        await using var launcherMigrationScope = launcherMigrationLifetime;
        // Public provider client IDs are embedded at publish time. Passing them here arms both
        // onboarding device flows and the launch identity resolver's refresh capability.
        using AccountOnboardingRuntime accounts = AccountOnboardingRuntimeComposer.ComposeWithAppearance(
            host,
            folders.Root,
            options: ComposeAccountOnboardingOptions(),
            observer: dispatchObservation);
#if NEXA_NATIVE_SERVICES
        await accounts.Initialization.ConfigureAwait(false);
#endif
        string jvmHostPath = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Nexa.Jvm.Host.exe" : "Nexa.Jvm.Host");
        using MinecraftRuntime minecraft = MinecraftRuntimeComposer.Compose(
            host,
            minecraftRootDirectory,
            identityResolver: accounts.LaunchIdentityResolver,
            observer: dispatchObservation,
            launcherVersion: buildInfo.ProductVersion,
#if NEXA_NATIVE_SERVICES
            packagedCurseForgeApiKey: ResolveEmbeddedSetting("NexaCurseForgeApiKey"),
#endif
#if !NEXA_NATIVE_SERVICES
            launchDiagnostics: launchDiagnostics,
#endif
            jvmHostExecutable: jvmHostPath,
            beforeProcessStart: memoryOptimization.BeforeLaunchAsync,
            gameWindowAppeared: pid =>
            {
                MinecraftWindowIntegration.DetachGameWindows(pid,
                    "Nexa.Minecraft." + pid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    message => host.Logging.Warn("Launch", message));
                var process = host.StateStore.ReadCollection<Nexa.Services.Minecraft.Process.MinecraftProcessSnapshot>(
                    host.StateStore.Resolve(Nexa.Services.Minecraft.Process.MinecraftProcessStateComposition.SessionsKey))
                    .Items.FirstOrDefault(item => item.ProcessId == pid && item.State is Nexa.Services.Minecraft.Process.MinecraftProcessState.Created or Nexa.Services.Minecraft.Process.MinecraftProcessState.Running);
                MinecraftWindowIntegration.ApplyGameWindowTitle(pid, process?.WindowTitle, message => host.Logging.Warn("Launch", message));
            });
#if NEXA_NATIVE_SERVICES
        await minecraft.Initialization.ConfigureAwait(false);
#endif
        if (safeMode && minecraft.Commands.TryResolve(Nexa.Services.Minecraft.Launch.MinecraftSafeLaunchSessionContract.Set, out var safeRoute))
        {
            var safeResult = await minecraft.Commands.Dispatch(safeRoute, new Nexa.Services.Minecraft.Launch.MinecraftSafeLaunchSessionCommand(true)).Completion.ConfigureAwait(false);
            if (!safeResult.IsSuccess) throw new IOException(safeResult.Error?.Message);
        }
        host.Logging.Debug(
            "Launcher",
            $"Runtime composition completed services={runtime.Host.Services.Count} "
            + $"commands={runtime.Commands.Count + minecraft.Commands.Count + accounts.Commands.Count} "
            + $"queries={runtime.Queries.Count + minecraft.Queries.Count}");

        setStage("load_pxml_shell");
        host.Logging.Info("Launcher", "Loading embedded PXML shell and attaching the host state bridge.");
        XsrUiShell shell = NxmlShellComposer.Compose(
            runtime.Host.StateStore,
            uiRuntime,
            new XsrUiShellOptions
            {
                Title = "NexaCL",
                Version = buildInfo.ProductVersion,
            },
            uiIntents);

        using var languageSession = new DesktopLanguageSession(shell, host.StateStore);

        using DesktopFeedbackService feedback = new();
        using var sidecarConfirmationUi = sidecarConfirmation.Attach(feedback);
        using var sidecarNotificationsUi = sidecarNotifications.Bind((caller, notice, token) => DesktopSidecarNotifications.Publish(feedback, caller, notice, token));
        using DesktopFeedbackPresenter feedbackPresenter = new(
            shell, uiIntents, feedback, runtime.Host.StateStore);
        if (storageStartupError is not null)
            feedback.Warn(ProductPresentationText.Term("program.copy.5241d5cbe8c91c04", shell.Renderer.LocalizeText) + storageStartupError.Message,
                localizeMessage: false);
        using DesktopTaskBubblePresenter taskBubble = new(shell, runtime.Host.StateStore);
        using TaskCenterRuntime taskCenter = TaskCenterRuntimeComposer.Compose(host, dispatchObservation);
        using TaskCenterController taskCenterPage = new(
            shell, uiIntents, taskCenter.Commands, runtime.Host.StateStore, taskBubble);

        // The launch page is the first product vertical slice: it routes navigation intents to
        // pages inside the shell content host and dispatches the real launch command.
        await using var powerPressureLifetime = host.PowerPressureLifetime;
        await using var networkCostLifetime = host.NetworkCostLifetime;
        setStage("network_cost_loading");
        await Task.WhenAll(host.StartNetworkCostMonitoringAsync(), host.StartPowerPressureMonitoringAsync()).WaitAsync(startup?.CancellationToken ?? default).ConfigureAwait(false);
        setStage("attach_product_controllers");
        AvaloniaUiPlatformActions platformActions = new() { LocalizeContentPicker = shell.Renderer.LocalizeText };
        using var sidecarClipboardUi = sidecarClipboard.Bind(new(platformActions.ReadExtensionClipboardAsync, platformActions.WriteExtensionClipboardAsync));
        using var sidecarFilePickerUi = sidecarFilePicker.Bind((caller, request, token) => platformActions.PickExternalFileAsync(
            DesktopOverlayText.Format("SidecarConfirmationTitle", new() { ["package"] = caller.PackageName }) + " — " + request.Title,
            (int)request.Kind, request.Extensions, token));
        using var sidecarShellUi = sidecarShell.Bind(new(
            (address, token) => { token.ThrowIfCancellationRequested(); platformActions.OpenHttpsUri(new Uri(address, UriKind.Absolute)); return Task.CompletedTask; },
            (path, token) => { token.ThrowIfCancellationRequested(); platformActions.OpenDirectory(path); return Task.CompletedTask; },
            async token => (await platformActions.ReadExtensionDisplaysAsync(token).ConfigureAwait(false))
                .Select(display => new Nexa.Services.Composition.Sidecars.HostDisplay(display.Id, display.Width, display.Height, display.Scale)).ToArray()));

        platformActions.MemoryPressureObserved += observation =>
        {
            if (OperatingSystem.IsWindows()) AvaloniaUiPlatformActions.SetGpuAvailableBudget(Nexa.Services.Capabilities.GpuProbes.ReadActiveGpuHeadroom());
            var pressure = host.SharedStateCache.ApplyMemoryPressure(observation.Pressure switch
            {
                AvaloniaUiMemoryPressure.Normal => Nexa.Services.Caching.StateCacheMemoryPressure.Normal,
                AvaloniaUiMemoryPressure.Elevated => Nexa.Services.Caching.StateCacheMemoryPressure.Elevated,
                AvaloniaUiMemoryPressure.Critical => Nexa.Services.Caching.StateCacheMemoryPressure.Critical,
                _ => Nexa.Services.Caching.StateCacheMemoryPressure.Unknown
            });
            sidecars.ReportMemoryConstraint(pressure.Pressure == Nexa.Services.Caching.StateCacheMemoryPressure.Critical);
        };
        var effectiveAppearance = new DesktopEffectiveAppearanceSource();
        await using var themes = new DesktopThemeSession(runtime.Queries, runtime.Commands, host.StateStore,
            shell, platformActions, effectiveAppearance, message => host.Logging.Warn("Themes", message), safeMode);
        using var sidecarThemeOptionsUi = sidecarThemeOptions.Bind(new(themes.SaveOptionsAsync, themes.ResetOptionsAsync,
            (input, token) => themes.ImportOptionsAsync(new(input.SourceIdentity, input.Values, input.ExpectedRevision),
                input.ThemeId, input.SchemaVersion, token)));
        using var sidecarThemeActivationUi = sidecarThemeActivation.Bind(new(
            (input, preview, token) => themes.ActivateExternalAsync(input.SourceIdentity, input.SourceRevision, input.ExpectedRevision, preview, token),
            themes.EndExternalPreviewAsync));
        watchedThemes = themes;
        using var sidecarNxmlSession = sidecarNxml.Attach(shell, uiIntents, host.StateStore,
            message => { host.Logging.Warn("Sidecar", message); feedback.Warn(message); },
            onboardingFallback: shell.Stage.Navigation.Current, onboarding: new DesktopOnboardingHistory(Path.Combine(folders.Root, "onboarding")), openLink: platformActions.OpenHttpsUri,
            importTheme: (path, token) => themes.ImportAsync(path, Nexa.Services.Themes.ThemeSourceKind.Package, false, token),
            imported: () => feedback.Success(ProductPresentationText.Raw("program.theme.imported")),
            copyText: async text =>
            {
                try { await platformActions.CopyTextAsync(text); feedback.Success(ProductPresentationText.Raw("native.clipboard.copied")); }
                catch (Exception error) when (error is InvalidOperationException or IOException or System.Runtime.InteropServices.ExternalException)
                { feedback.Warn(ProductPresentationText.Raw("native.clipboard.copy-failed")); }
            });
        themes.SaveCommittedStartup = (identity, snapshot) => SaveThemeStartupCacheAsync(folders.Root, identity, snapshot);
        using var appearanceSession = new DesktopAppearanceSession(shell, host.StateStore, platformActions, effectiveAppearance: effectiveAppearance);
        await using var customAppearance = safeMode ? null : new CustomAppearanceSession(runtime.Queries, host.StateStore, shell, platformActions, message => host.Logging.Warn("Appearance", message), effectiveAppearance);
        await using var mediaSession = safeMode ? null : new DesktopMediaSession(runtime.Queries, runtime.Commands, host.StateStore, shell, uiIntents, platformActions, message => host.Logging.Warn("Media", message), effectiveAppearance,
            saveThemeVolumeAsync: themes.SetMediaVolumeAsync);
        if (mediaSession is not null) themes.WaitForAppearanceConsumers = mediaSession.WaitForGenerationAsync;
        using var gameWindows = new DesktopGameWindowSession(host.StateStore, AvaloniaUiPlatformActions.PostToUiThread,
            platformActions.HideWindow, platformActions.MinimizeWindow, platformActions.RestoreWindow, platformActions.RequestClose,
            message => host.Logging.Warn("Launch", message));
        using var presentationSession = new DesktopPresentationSession(shell, host.StateStore,
            platformActions.SetWindowResizeEnabled, platformActions.SetAnimationFrameRate,
            runtime.Queries, platformActions.PostToWindow, effectiveAppearance);
        platformActions.InputObserved += kind => host.InputUsage.Record(kind switch
        {
            AvaloniaUiInputKind.Keyboard => InputUsageKind.Keyboard,
            AvaloniaUiInputKind.Mouse => InputUsageKind.Mouse,
            AvaloniaUiInputKind.Touch => InputUsageKind.Touch,
            AvaloniaUiInputKind.Controller => InputUsageKind.Controller,
            _ => InputUsageKind.Unknown,
        });
        using MinecraftLibraryRuntime library = MinecraftLibraryRuntimeComposer.Compose(host, minecraftRootDirectory, minecraft.Instances, dispatchObservation);
#if NEXA_NATIVE_SERVICES
        await library.Initialization.ConfigureAwait(false);
#endif
        migrationLibrary = library.Service;
        string? packagedCurseForgeApiKey = ResolveEmbeddedSetting("NexaCurseForgeApiKey");
        using InstallCatalogRuntime installCatalog = InstallCatalogRuntimeComposer.Compose(host, observer: dispatchObservation,
            packagedCurseForgeApiKey: packagedCurseForgeApiKey);
#if NEXA_NATIVE_SERVICES
        await installCatalog.Initialization.ConfigureAwait(false);
#endif
        using MinecraftInstallRuntime installRun = MinecraftInstallRuntimeComposer.Compose(host, observer: dispatchObservation,
            packagedCurseForgeApiKey: packagedCurseForgeApiKey);
#if NEXA_NATIVE_SERVICES
        await installRun.Initialization.ConfigureAwait(false);
#endif
        migrationInstaller = installRun.Service;
        var folderImports = MinecraftFolderImportRuntimeComposer.Compose(host, library.Service, installRun.Service, dispatchObservation);
        using MinecraftDropController dropController = new(platformActions, folderImports, library.Commands, host.StateStore, feedback);
        // A committed install grows the version library immediately: rescan the active root.
        installRun.Service.Installed += root => _ = library.Service.RefreshAsync();
        installRun.Service.Renamed += (root, previous, current) => _ = RememberLibraryRenameAsync(root, previous, current);
        async Task RememberLibraryRenameAsync(string root, string previous, string current)
        {
            var remembered = await library.Service.RememberRenamedAsync(root, previous, current).ConfigureAwait(false);
            if (!remembered.IsSuccess) feedback.Warn(ProductPresentationText.Raw("program.copy.274e2484303728dc"));
        }
        await using LaunchPageController launchPage = new(
            shell,
            uiIntents,
            minecraft,
            runtime.Commands,
            runtime.Host.StateStore,
            library, feedback, accountCommands: accounts.Commands,
            directoryEffects: new NativeVersionDirectoryEffects(platformActions, dropController.OpenFile), installCatalogCommands: installCatalog.Commands, installCatalogQueries: installCatalog.Queries, installRunCommands: installRun.Commands, recoveryQueries: runtime.Queries);
        platformActions.ExtensionShortcutRequested = sidecarNxml.HandleShortcut;
        launchPage.CopyProcessLogText = platformActions.CopyTextAsync;
        using WardrobePageController wardrobePage = new(shell, uiIntents, accounts.Queries!, accounts.Commands, host.StateStore, feedback);
        wardrobePage.ConfigureFilePicker(platformActions.PickSkinFileAsync);
        wardrobePage.ConfigureOpenUrl(platformActions.OpenHttpsUri);
        using WardrobeLibraryPageController wardrobeLibrary = new(shell, uiIntents, accounts.Queries!, accounts.Commands, host.StateStore, feedback);
        wardrobeLibrary.ConfigureOpenUrl(platformActions.OpenHttpsUri);
        wardrobeLibrary.ConfigureBack(() => uiIntents.Emit(XsrSemanticId.Parse("ui.page.back"), wardrobeLibrary.Page, XsrCorrelationId.Create()));
        wardrobePage.ConfigureLibrary(() => launchPage.OpenWardrobeLibraryPage(wardrobeLibrary.Page, wardrobePage.LibraryButton));
        launchPage.WardrobePage = wardrobePage.Page;
        using AccountFormController accountForm = new(shell, uiIntents, accounts.Commands,
            runtime.Host.StateStore, launchPage.AccountBody, feedback,
            new NativeAccountUiEffects(platformActions), runtime.Host.Logging);
        var recoveryRoots = host.StateStore.Read<MinecraftLibrarySnapshot>(host.StateStore.Resolve(MinecraftLibraryContract.StateKey)).Value?.Directories
            .Select(directory => directory.Path).ToArray() ?? [minecraftRootDirectory];
        await using var installRecovery = new DesktopInstallRecoverySession(installRun.Commands, recoveryRoots,
            message => host.Logging.Warn("Install", message), minecraft.Commands, runtime.Commands);
        await new DesktopStartupReadiness(setStage, startup?.CancellationToken ?? default)
            .RunAsync("startup_local_recovery", token => installRecovery.InitialReady.WaitAsync(token)).ConfigureAwait(false);
        launchPage.Attach();
        using SettingsPageController settingsPage = new(shell, uiIntents, runtime.Queries, runtime.Commands, host.StateStore, feedback);
        settingsPage.ThemeSession = themes;
        settingsPage.ConfigureThemePickers((request, token) => PickThemeResourcesAsync(platformActions, request, token),
            token => platformActions.PickThemeOptionsFileAsync(token),
            async token => { token.ThrowIfCancellationRequested(); var path = await platformActions.PickExportDirectoryAsync().ConfigureAwait(false); token.ThrowIfCancellationRequested(); return path; });
        settingsPage.OpenAboutLink = platformActions.OpenHttpsUri;
        settingsPage.OpenAdvancedSettingsFile = () =>
        {
            try { platformActions.OpenLocalFile(Path.Combine(settingsFolder, "settings.json")); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                or ArgumentException or InvalidOperationException or NotSupportedException)
            { feedback.Error(ProductPresentationText.Raw("program.copy.0037a8119d3414e3")); }
        };
        settingsPage.ExportDiagnostics = token => ExportDiagnosticsAsync(runtime.Host, platformActions, buildInfo.ProductVersion, token);
        settingsPage.OpenLogDirectory = () => platformActions.OpenDirectory(logDirectory);
        settingsPage.ExportLogs = token => sink is null ? Task.FromException<bool>(new IOException("磁盘日志不可用。")) : ExportLogsAsync(sink, platformActions, token);
        settingsPage.ConfigureStoragePreferences(async token =>
        {
            token.ThrowIfCancellationRequested();
            string? selected = await platformActions.PickStorageDirectoryAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return selected;
        }, platformActions.RequestClose);
        settingsPage.ConfigureContentWorkspace(async token =>
        {
            token.ThrowIfCancellationRequested();
            var path = await platformActions.PickStorageDirectoryAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested(); return path;
        }, token => platformActions.PickWorkspaceJsonAsync(token),
            () => string.Join("\n", host.Logging.GetSnapshot().Select(entry => entry.Message)));
        settingsPage.ConfigureDiagnosticAi(true);
        settingsPage.ConfigureLauncherMigration(async token =>
        {
            token.ThrowIfCancellationRequested();
            var path = await platformActions.PickStorageDirectoryAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested(); return path;
        }, library.Commands);
        settingsPage.TelemetryRequired = buildInfo.DiagnosticsRequired;
        bool restartAfterUpdate = false, restartInTrayAfterUpdate = false;
        settingsPage.ConfigureUpdates(updateQueries, new(buildInfo.ProductVersion, updateRid, updateChannel), platformActions.OpenHttpsUri,
            automaticUpdate, () => { restartAfterUpdate = true; platformActions.RequestClose(); },
            error => host.Logging.Error("Update", "自动更新失败。", ExceptionDiagnostics.Describe(error)));
        // Headless validation must not race a live release check: an installed build would otherwise
        // open the update offer dialog over the fixtures whenever the network answers in time.
        if (!args.Contains("--validate-shell", StringComparer.OrdinalIgnoreCase)
            && !args.Contains("--validate-themes", StringComparer.OrdinalIgnoreCase))
            settingsPage.ConfigureBackgroundUpdates(new Nexa.Platform.Updates.AutomaticUpdateHost().IsSystemInstallation,
                () => { restartInTrayAfterUpdate = true; platformActions.RequestClose(); });
        platformActions.WindowHiddenToTray += settingsPage.NotifyHiddenToTray;
        settingsPage.ConfigureSidecarUpdates(sidecarUpdates, () =>
        {
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            _restartAfterExit = () => System.Diagnostics.Process.Start(start)?.Dispose();
            platformActions.RequestClose();
        }, () => sidecars.UpdateRegistrations);
        launchPage.SettingsPage = settingsPage.Page;
        using var resourcesRuntime = ResourceCatalogRuntimeComposer.ComposeWithInstallation(source: null, observer: dispatchObservation, host: host,
            favoritesPath: Path.Combine(settingsFolder, "resources-favorites.json"), installer: installRun.Service,
            packagedCurseForgeApiKey: packagedCurseForgeApiKey);
#if NEXA_NATIVE_SERVICES
        await resourcesRuntime.Initialization.ConfigureAwait(false);
#endif
        sidecarBusiness.Bind("foundation", runtime.Commands, runtime.Queries);
        sidecarBusiness.Bind("accounts", accounts.Commands, accounts.Queries);
        sidecarBusiness.Bind("minecraft", minecraft.Commands, minecraft.Queries);
        sidecarBusiness.Bind("library", library.Commands, null);
        sidecarBusiness.Bind("catalog", resourcesRuntime.Commands, resourcesRuntime.Queries);
        sidecarBusiness.Bind("folders", folderImports.Commands, folderImports.Queries);
        sidecarBusiness.Bind("install.catalog", installCatalog.Commands, installCatalog.Queries);
        sidecarBusiness.Bind("install.edit", installCatalog.Commands, installCatalog.Queries);
        sidecarBusiness.Bind("install.run", installRun.Commands, installRun.Queries);
        var hostEffects = CreateSidecarHostEffects(host, accounts.LaunchIdentityResolver ?? host.Accounts, runtime.Queries, dispatchObservation);
        sidecarEffects.Bind("effects", hostEffects.Commands, hostEffects.Queries);
        sidecarEffects.Bind("minecraft", minecraft.Commands, minecraft.Queries);
        sidecarEffects.CompleteComposition();
        sidecarBusiness.CompleteComposition();
        settingsPage.ConfigureOnlineContent(resourcesRuntime.Queries, platformActions.OpenHttpsUri, resourcesRuntime.Commands);
        using var resourcesPage = new ResourcesPageController(shell, uiIntents, resourcesRuntime.Queries,
            host.StateStore, platformActions.OpenHttpsUri, functionPatches, sidecarSignals, sidecarUi);
        launchPage.ResourcesPage = resourcesPage.Page;
        resourcesPage.ConfigureDownloads(resourcesRuntime.Commands!, platformActions.PickDownloadDirectoryAsync, feedback);
        resourcesPage.ConfigureModpackRoot(() => ((MinecraftLibrarySnapshot?)host.StateStore.ReadAppliedValue(host.StateStore.Resolve(MinecraftLibraryContract.StateKey)))?.RootDirectory);
        resourcesPage.ConfigureModpackImport(() => platformActions.PickModpackFileAsync(), dropController.OpenFile);
        resourcesPage.ConfigureInstanceFilter(installCatalog.Queries, () =>
        {
            var selected = ((MinecraftLibrarySnapshot?)host.StateStore.ReadAppliedValue(host.StateStore.Resolve(MinecraftLibraryContract.StateKey)))?.SelectedInstance;
            return selected is null ? null : new Nexa.Services.Minecraft.Install.MinecraftInstallEditQuery(
                Path.GetDirectoryName(Path.GetDirectoryName(selected.DirectoryPath))!, selected.Id);
        }, installCatalog.Commands);
        using SettingsPageController versionSettings = new(shell, uiIntents, runtime.Queries, runtime.Commands, host.StateStore, feedback,
            () => ((MinecraftLibrarySnapshot?)host.StateStore.ReadAppliedValue(host.StateStore.Resolve(MinecraftLibraryContract.StateKey)))?.SelectedInstance?.DirectoryPath);
        launchPage.VersionSettingsPage = versionSettings.Page;
        versionSettings.ExportDiagnostics = settingsPage.ExportDiagnostics;
        versionSettings.OpenManagementDirectory = platformActions.OpenDirectory;
        versionSettings.LaunchManagementInstance = launchPage.LaunchInstance;
        versionSettings.ModifyManagementInstance = launchPage.ModifyInstance;
        versionSettings.JoinManagementServer = launchPage.JoinServer;
        versionSettings.ConfigureOnlineContent(resourcesRuntime.Queries, platformActions.OpenHttpsUri, resourcesRuntime.Commands);
        versionSettings.ConfigureExport(platformActions.PickDownloadDirectoryAsync);
        versionSettings.ConfigureModpackUpdates(folderImports.Queries, folderImports.Commands, () => platformActions.PickModpackFileAsync());
        versionSettings.SelectDataPackFileAsync = () => platformActions.PickDataPackFileAsync();
        versionSettings.CopyScreenshotAsync = platformActions.CopyScreenshotAsync;
        versionSettings.ShareScreenshotAsync = platformActions.ShareScreenshotAsync;
        if (OperatingSystem.IsMacOS()) versionSettings.PreviewScreenshotAsync = AvaloniaUiPlatformActions.PreviewScreenshotAsync;
        versionSettings.PickRemediationJava = platformActions.PickJavaFileAsync;
        settingsPage.PickRemediationJava = platformActions.PickJavaFileAsync;
        settingsPage.ConfigureSettingsTransfer(token => platformActions.ReadJsonDocumentAsync(1024 * 1024, () => shell.Renderer.LocalizeText(ProductPresentationText.Raw("program.copy.1a80d4a192698b02")), token),
            (document, token) => platformActions.SaveJsonDocumentAsync(document, 1024 * 1024, () => shell.Renderer.LocalizeText(ProductPresentationText.Raw("program.copy.fe017784aa548855")), token));
        versionSettings.ConfigureSettingsTransfer(token => platformActions.ReadJsonDocumentAsync(1024 * 1024, () => shell.Renderer.LocalizeText(ProductPresentationText.Raw("program.copy.1a80d4a192698b02")), token),
            (document, token) => platformActions.SaveJsonDocumentAsync(document, 1024 * 1024, () => shell.Renderer.LocalizeText(ProductPresentationText.Raw("program.copy.fe017784aa548855")), token));
        versionSettings.ManagementChanged = () =>
        {
            if (library.Commands.TryResolve(MinecraftLibraryRoutes.Refresh, out var refresh))
                _ = library.Commands.Dispatch(refresh, new MinecraftLibraryRefreshCommand());
        };
        // The launch page projects launch-progress cells into overlay display strings, so the
        // composition root adds its observer to the shared store fan-out.
        using IDisposable launchStateSubscription = stateObservation.Subscribe(launchPage.StateObserver);
        host.Logging.Info("Launcher", "Product controllers attached; initial instance scan scheduled.");
        session.Enter(XsrLifecyclePhase.Running);

        Console.WriteLine(
            $"Nexa foundation composed: {runtime.Host.Services.Count} services, "
            + $"{runtime.Commands.Count} command routes, {runtime.Queries.Count} query routes over one host state store; "
            + $"Minecraft routes: {minecraft.Commands.Count} commands/{minecraft.Queries.Count} queries; "
            + $"Sidecar routes: {sidecarApi.Commands.Count} commands/{sidecarApi.Queries.Count} queries; UI style: {shell.Style}.");
        bool validateThemes = args.Contains("--validate-themes", StringComparer.OrdinalIgnoreCase);
        if (validateThemes || args.Contains("--validate-shell", StringComparer.OrdinalIgnoreCase))
        {
            if (args.FirstOrDefault(argument => argument.StartsWith("--require-sidecar=", StringComparison.Ordinal)) is { } requiredSidecar)
            {
                await sidecarLifetime.InitialReady.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                if (!sidecars.TryGetSession(requiredSidecar[18..], out _))
                    throw new InvalidDataException("Required signed Sidecar did not reach an active production session.");
                Console.WriteLine("Required Sidecar passed production signature verification and authenticated activation.");
            }
            await themes.PrepareStartupAsync(CancellationToken.None).ConfigureAwait(false);
            setStage("validate_shell");
            host.Logging.Info("Launcher", "Headless shell validation started viewport=1280x800");
            XsrUiScene scene = shell.Render(new XsrUiSize(1280, 800));
            try
            {
                if (validateThemes)
                    await ValidateThemesAsync(shell, themes, settingsPage, uiIntents, host.StateStore).ConfigureAwait(false);
                else
                {
                    await ValidateDynamicNetworkPageAsync(shell, settingsPage, uiIntents).ConfigureAwait(false);
                    await ValidateDynamicLaunchInstallAsync().ConfigureAwait(false);
                    await ValidateDynamicLaunchInstallAsync(country: "CN").ConfigureAwait(false);
                    await ValidateDynamicSettingsMigrationAsync(shell, host.StateStore, uiIntents).ConfigureAwait(false);
                    ValidateDynamicTaskPage(shell, taskCenterPage, host.Tasks, uiIntents);
                    ValidateDynamicDock(shell, host.StateStore);
                    ValidateDynamicGlobalOverlays(shell, host.StateStore, uiIntents, feedback);
                    ValidateDynamicVersionSelection(shell, host.StateStore);
                    ValidateDynamicBootstrap(shell, host.StateStore);
                    ValidateDynamicWardrobe(shell, host.StateStore);
                    ValidateDynamicResources(shell, host.StateStore, uiIntents);
                }
            }
            catch (Exception failure) when (failure is InvalidOperationException or InvalidDataException)
            {
                // Validation messages are fixed fixture descriptions; packaged smoke logs redact exception text otherwise.
                Console.Error.WriteLine("Shell validation failed: " + failure.Message);
                throw;
            }
            Console.WriteLine($"NXML shell and dynamic network templates validated: {scene.Count} shell semantic nodes.");
            host.Logging.Info("Launcher", $"Headless shell validation completed nodes={scene.Count}");
            sidecarContext.MarkStopping();
            setStage("shutdown");
            session.Enter(XsrLifecyclePhase.Stopping);
            session.Enter(XsrLifecyclePhase.Stopped);
            appearanceSession.Dispose();
            launchPage.Dispose();
            accountForm.Dispose();
            wardrobePage.Dispose();
            settingsPage.Dispose();
            versionSettings.Dispose();
            resourcesPage.Dispose();
            taskCenterPage.Dispose();
            dropController.Dispose();
            await sidecarLifetime.DisposeAsync().ConfigureAwait(false);
            await launchPage.DisposeAsync().ConfigureAwait(false);
            await host.Accounts.DisposeAsync().ConfigureAwait(false);
            return 0;
        }

        await using var telemetry = new LauncherTelemetryRuntime(host, rollouts, updateService, ResolveInformationalVersion());
        var telemetrySession = telemetry.Session;
        using IDisposable? telemetrySubscription = telemetrySession is null ? null : stateObservation.Subscribe(telemetrySession);
        operationLog.Diagnostics = telemetrySession;
#if NEXA_NATIVE_SERVICES
        await rollouts.StartAsync().ConfigureAwait(false);
#else
        rollouts.Start();
#endif
        var installExit = new DesktopInstallExitCoordinator(host.StateStore, installRun.Commands, feedback, platformActions.RequestClose, minecraft.Commands, localize: shell.Renderer.LocalizeText);
        using var launchExit = new DesktopLaunchExitCoordinator(() => minecraft.LaunchCoordinator!.HasPendingFinalization,
            minecraft.LaunchCoordinator!.WaitForFinalizationAsync, platformActions.PostToWindow, platformActions.RequestClose, feedback);
        platformActions.CloseRequested = () => installExit.CanClose() && launchExit.CanClose();
        await using var desktopIntegration = new DesktopIntegrationSession(shell, uiIntents, host.StateStore, platformActions, instance, args,
            message => { host.Logging.Warn("Desktop", message); feedback.Warn(message); }, openFile: dropController.OpenFile, registerProtocol: !safeMode, notify: message => feedback.Info(message), openExtension: sidecarNxml.EnqueueExternal, openTheme: settingsPage.ImportThemeFile, openInstance: launchPage.RunInstance,
            log: message => host.Logging.Warn("Desktop", message));
        using var commandPalette = new DesktopCommandPalette(shell, uiIntents, host.StateStore, platformActions,
            route => desktopIntegration.ActivateProtocol("nexacl://" + route.Id));
        using var gamepadEntry = new GamepadEntrySession(shell, uiIntents, host.StateStore, platformActions);
        settingsPage.OpenAdvancedCommandPalette = commandPalette.Open;
        settingsPage.CopyAdvancedSettingsTextAsync = platformActions.CopyTextAsync;
        await using var systemPreferences = safeMode ? null : new SystemPreferencesSession(runtime.Queries, host.StateStore,
            platformActions, feedback, desktopIntegration.ActivateProtocol, message => host.Logging.Warn("Desktop", message),
            startupNavigate: args.Any(argument => argument.StartsWith("nexacl:", StringComparison.OrdinalIgnoreCase)
                || DesktopActivation.TryFile(argument, out _)) ? null : destination =>
                {
                    if (!desktopIntegration.HasExplicitActivation)
                        desktopIntegration.ActivateProtocol("nexacl://" + destination.ToString().ToLowerInvariant());
                },
            setLaunchHints: launchPage.SetStartupHintsVisible, effectiveAppearance: effectiveAppearance);
        int exitCode;
        try
        {
            await PrepareNormalStartupAsync(startup, shell, platformActions, launchPage, settingsPage, versionSettings,
                resourcesPage, customAppearance, mediaSession, presentationSession, systemPreferences, setStage, host.Logging,
                desktopIntegration, sidecarLifetime, host.StateStore, themes).ConfigureAwait(false);
            sidecarContext.MarkReady(() => platformActions.IsNativeWindowReady);
            using var communityHttp = host.CreateHttpClient(allowAutoRedirect: false);
#if NEXA_NATIVE_SERVICES
            await networking.Updates.ConfigureCommunityAsync(Path.Combine(folders.Root, "community-state.json")).ConfigureAwait(false);
            var community = networking.Updates;
#else
            await using var community = new Nexa.Services.Community.LauncherCommunityService(Path.Combine(folders.Root, "community-state.json"), communityHttp);
#endif
            try
            {
#if NEXA_NATIVE_SERVICES
                var messages = await community.StartCommunityAsync().ConfigureAwait(false);
#else
                var messages = await community.StartAsync().ConfigureAwait(false);
#endif
                foreach (var message in messages.Announcements)
                    feedback.ShowDialog("community." + message.Id, message.Title, message.Body, ProductPresentationText.Raw("native.community.read"), ProductPresentationText.Raw("native.community.later"),
                        accepted => { if (accepted) _ = AcknowledgeCommunityAsync(community, message, host.Logging); },
                        localizeMessage: false, localizeTitle: false);
                if (messages.SurveyDue)
                    feedback.ShowDialog("community.survey", ProductPresentationText.Raw("native.community.survey-title"), ProductPresentationText.Raw("native.community.survey-message"), ProductPresentationText.Raw("native.community.survey-open"), ProductPresentationText.Raw("native.community.survey-skip"),
                        accepted => { if (accepted) platformActions.OpenHttpsUri(new Uri("https://pcln.top/feedback?version=" + Uri.EscapeDataString(ResolveInformationalVersion().Split('+')[0]))); });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { host.Logging.Error("Community", "无法读取启动反馈状态。", ExceptionDiagnostics.Describe(error)); }
            // An update restart from the tray returns to the tray.
            if (args.Contains("--tray", StringComparer.Ordinal)) platformActions.StartInTray();
            setStage("gui_lifetime");
            host.Logging.Info("Launcher", "Entering Avalonia GUI lifetime.");
            exitCode = startup is not null
                ? AvaloniaUiShellHost.Run(startup, shell, platformActions)
                : AvaloniaUiShellHost.Run(shell, args, platformActions, disableHardwareAcceleration);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
        {
            telemetrySession?.Record("app.failure", "failed");
            throw;
        }
        finally
        {
            sidecarContext.MarkStopping();
            // Dispose UI objects on the GUI thread before the first asynchronous handoff.
            gamepadEntry.Dispose();
            appearanceSession.Dispose();
            launchPage.Dispose();
            accountForm.Dispose();
            wardrobePage.Dispose();
            settingsPage.Dispose();
            versionSettings.Dispose();
            resourcesPage.Dispose();
            taskCenterPage.Dispose();
            dropController.Dispose();
            installRecovery.Dispose();
            if (launcherMigrationLifetime is not null) await launcherMigrationLifetime.DisposeAsync().ConfigureAwait(false);
            await sidecarLifetime.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(launchPage.DisposeAsync().AsTask(), installRecovery.DisposeAsync().AsTask()).ConfigureAwait(false);
            await host.Accounts.DisposeAsync().ConfigureAwait(false);
            await telemetry.DisposeAsync().ConfigureAwait(false);
            await networking.DisposeAsync().ConfigureAwait(false);
        }
        setStage("shutdown");
        host.Logging.Info("Launcher", $"GUI lifetime completed exit_code={exitCode}; releasing session resources.");
        session.Enter(XsrLifecyclePhase.Stopping);
        session.Enter(XsrLifecyclePhase.Stopped);
        platformActions.WindowHiddenToTray -= settingsPage.NotifyHiddenToTray;
        if (exitCode == 0 && restartInTrayAfterUpdate) _restartAfterExit = StartupUpdateRestart(["--tray"]);
        else if (exitCode == 0 && restartAfterUpdate) _restartAfterExit = automaticUpdate.Restart;
        else if (exitCode == 0 && settingsPage.PendingCloseUpdate is { } closeUpdate)
        {
            // "Update when closing": the window is already gone, so any OS authorization prompt
            // belongs to the user's own close. The next launch starts the new version.
            setStage("close_update");
            try { await automaticUpdate.InstallAsync(closeUpdate.Version, closeUpdate.Channel, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
            { host.Logging.Warn("Update", "关闭时更新未完成：" + error.Message); }
        }
        return exitCode;
    }

#if NEXA_NATIVE_SERVICES
    private static async Task AcknowledgeCommunityAsync(Nexa.Native.Updates.Client.NativeUpdatesClient service,
#else
    private static async Task AcknowledgeCommunityAsync(Nexa.Services.Community.LauncherCommunityService service,
#endif
        Nexa.Services.Community.LauncherAnnouncement message, LogService log)
    {
        try
        {
#if NEXA_NATIVE_SERVICES
            await service.AcknowledgeCommunityAsync(message).ConfigureAwait(false);
#else
            await service.AcknowledgeAsync(message).ConfigureAwait(false);
#endif
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { log.Error("Community", "无法保存公告已读状态。", ExceptionDiagnostics.Describe(error)); }
    }

    private static async Task<int> RunFirstRunAsync(string[] args, FirstRunService service, bool validate, DesktopSingleInstance? instance,
        bool disableHardwareAcceleration, AvaloniaUiStartupSession? startup, Action<string> setStage)
    {
        XsrUiRuntimeContext context = new();
        XsrStateStoreBuilder builder = new();
        LaunchPageState.DeclareState(builder);
        Nexa.Services.Logging.LogService.DeclareState(builder);
        var store = builder.Build(context.StateBridge);
        using var setupLog = new Nexa.Services.Logging.LogService(store);
        DesktopUiIntentSink intents = new();
        var shell = NxmlShellComposer.Compose(store, context, new XsrUiShellOptions
        { Title = "NexaCL", Version = ResolveInformationalVersion() }, intents);
        using var languageSession = new DesktopLanguageSession(shell, store);
        var runtime = FirstRunRuntimeComposer.Compose(service);
        runtime.Queries.TryResolve(FirstRunContract.Status, out var read);
        var status = await runtime.Queries.QueryAsync<FirstRunQuery, FirstRunStatus>(read, new()).ConfigureAwait(false);
        if (!status.IsSuccess) throw new IOException(status.Error?.Message ?? ProductPresentationText.Raw("program.copy.ee29f105c75ef61a"));
        AvaloniaUiPlatformActions platform = new() { LocalizeContentPicker = shell.Renderer.LocalizeText };
        List<string> nativeFiles = [];
        using IDisposable? nativeFileSubscription = OperatingSystem.IsMacOS() ? DesktopNativeFileActivation.Subscribe(file =>
        {
            if (instance is not null) instance.QueueActivation(DesktopDestination.Activate, file);
            else if (nativeFiles.Count < 16) nativeFiles.Add(file);
        }) : null;
        platform.ProtocolActivated += uri =>
        {
            if (DesktopActivation.TryParse(uri, out DesktopDestination requested))
            {
                if (instance is not null) instance.QueueActivation(requested, requested is DesktopDestination.Extension or DesktopDestination.RunInstance ? uri : null);
                else if (requested is DesktopDestination.Extension or DesktopDestination.RunInstance) { if (nativeFiles.Count < 16) nativeFiles.Add(uri); }
                else _setupDestination = requested;
                platform.RestoreWindow();
            }
        };
        if (instance is not null) instance.Wake = () => platform.PostToWindow(() =>
        { platform.RestoreWindow(); });
        if (instance is not null) platform.WindowClosed += instance.BeginShutdown;
        using var appearanceSession = new DesktopAppearanceSession(shell, store, platform,
            startup?.Appearance.ThemeMode ?? XsrUiThemeMode.System);
        shell.Renderer.ReducedMotion = startup?.Appearance.ReducedMotion ?? false;
        using var controller = new FirstRunController(shell, intents, store, runtime, status.Value!, platform.PickDirectoryAsync, platform.RequestClose);
        if (validate)
        {
            for (int step = 0; step < 4; step++)
            {
                shell.Render(new XsrUiSize(1024, 600));
                if (step < 3) intents.Emit(Nexa.Xsr.XsrSemanticId.Parse("ui.setup.next"), default, Nexa.Xsr.XsrCorrelationId.Create());
            }
            return 0;
        }
        var setupNxml = new DesktopSidecarNxml(store);
        shell.Render(new XsrUiSize(1024, 600));
        using var setupExtensions = setupNxml.Attach(shell, intents, store, message => setupLog.Warn("Sidecar", message), controller.Page,
            openLink: platform.OpenHttpsUri, copyText: platform.CopyTextAsync,
            firstRun: controller);
#if NEXA_NATIVE_SERVICES
        using var setupSidecarHttp = Nexa.Native.Network.Client.NativeHttpClients.CreateDefault();
#else
        using var setupSidecarHttp = new HttpClient();
#endif
#if NEXA_NATIVE_SERVICES
        await using var setupSidecarUpdates = SidecarStartup.CreateUpdater(setupSidecarHttp, status.Value!.DataDirectory, ResolveBuildInfo().ProductVersion);
#else
        using var setupSidecarUpdates = SidecarStartup.CreateUpdater(setupSidecarHttp, status.Value!.DataDirectory, ResolveBuildInfo().ProductVersion);
#endif
        var setupOverrides = await SidecarStartup.ResolveUpdatesAsync(setupSidecarUpdates, setupLog).ConfigureAwait(false);
        var setupSidecars = SidecarStartup.Create(setupLog, nxmlModules: setupNxml.Runtime, packageOverrides: setupOverrides);
        using var setupSidecarLifetime = SidecarStartup.StartLifetime(setupSidecars, setupLog, !args.Contains("--safe-mode", StringComparer.OrdinalIgnoreCase));
        controller.ConfigureExtensions(setupSidecarLifetime.InitialReady);
        try { await setupSidecarLifetime.InitialReady.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (TimeoutException) { setupLog.Warn("Sidecar", "First-run Sidecar discovery is continuing in the background."); }
        await PrepareFirstRunStartupAsync(startup, shell, platform, setStage).ConfigureAwait(false);
        setStage("first_run_lifetime");
        int result = startup is not null
            ? AvaloniaUiShellHost.Run(startup, shell, platform)
            : AvaloniaUiShellHost.Run(shell, args, platform, disableHardwareAcceleration);
        if (controller.Completed)
        {
            // Avalonia has one application lifetime per process. Reopen after saving the
            // bootstrap locator so every service starts with the selected data root.
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath ?? throw new IOException(ProductPresentationText.Raw("program.copy.34af0229e0340fa1")))
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            DesktopDestination nextDestination = _setupDestination;
            if (instance is not null)
            {
                while (instance.TryTakeActivation(out DesktopInstanceActivation requested))
                {
                    if (requested.Destination is not (DesktopDestination.Activate or DesktopDestination.Extension or DesktopDestination.RunInstance)) nextDestination = requested.Destination;
                    if (requested.File is { } file && !args.Contains(file, StringComparer.Ordinal)) start.ArgumentList.Add(file);
                }
            }
            foreach (string file in nativeFiles.Distinct(Nexa.Core.PathIdentity.Comparer))
                if (!args.Contains(file, Nexa.Core.PathIdentity.Comparer)) start.ArgumentList.Add(file);
            foreach (string argument in args)
                if (nextDestination == DesktopDestination.Activate || DesktopActivation.TryExtension(argument, out _, out _) || Nexa.Services.Minecraft.Management.InstanceLaunchScriptContract.TryLink(argument, out _, out _) || !argument.StartsWith("nexacl:", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(argument);
            if (nextDestination is not (DesktopDestination.Activate or DesktopDestination.RunInstance)) start.ArgumentList.Add("nexacl://" + nextDestination.ToString().ToLowerInvariant());
            _restartAfterExit = () => System.Diagnostics.Process.Start(start)?.Dispose();
        }
        return result;
    }
}
