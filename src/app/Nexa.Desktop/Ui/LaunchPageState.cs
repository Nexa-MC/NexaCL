using Nexa.Xsr;
using Nexa.Xsr.State;

namespace Nexa.Desktop.Ui;

/// <summary>
/// Desktop-owned projection state for the launch page. These cells live in the shared host store
/// but describe product presentation, so Services neither declares nor names them.
/// </summary>
internal static class LaunchPageState
{
    public const string OwnerName = "Nexa.Desktop.LaunchPage";

    public static readonly XsrSemanticId ProfileNameKey = XsrSemanticId.Parse("launch.profile.name");
    public static readonly XsrSemanticId ProfileKindKey = XsrSemanticId.Parse("launch.profile.kind");
    public static readonly XsrSemanticId AccountPickerKey = XsrSemanticId.Parse("launch.account.picker");
    public static readonly XsrSemanticId AccountRosterVisibleKey = XsrSemanticId.Parse("launch.account.roster-visible");
    public static readonly XsrSemanticId AccountSelectedVisibleKey = XsrSemanticId.Parse("launch.account.selected-visible");
    public static readonly XsrSemanticId AccountCanReturnKey = XsrSemanticId.Parse("launch.account.can-return");
    public static readonly XsrSemanticId AccountHintKey = XsrSemanticId.Parse("launch.account.hint");
    public static readonly XsrSemanticId AccountHintVisibleKey = XsrSemanticId.Parse("launch.account.hint-visible");
    public static readonly XsrSemanticId AccountEmptyVisibleKey = XsrSemanticId.Parse("launch.account.empty-visible");
    public static readonly XsrSemanticId AccountTitleKey = XsrSemanticId.Parse("launch.account.title");
    public static readonly XsrSemanticId AccountTransitionKey = XsrSemanticId.Parse("launch.account.transition");
    public static readonly XsrSemanticId TitleTransitionKey = XsrSemanticId.Parse("launch.navigation.title");
    public static readonly XsrSemanticId TitleRootKey = XsrSemanticId.Parse("launch.navigation.root");
    public static readonly XsrSemanticId TitleSubpageKey = XsrSemanticId.Parse("launch.navigation.subpage");
    public static readonly XsrSemanticId TitleCaptionKey = XsrSemanticId.Parse("launch.navigation.caption");
    public static readonly XsrSemanticId InstallNavigationVisibleKey = XsrSemanticId.Parse("launch.navigation.install-visible");
    public static readonly XsrSemanticId JavaInstallTitleKey = XsrSemanticId.Parse("launch.install.title");
    public static readonly XsrSemanticId AccountBackVisibleKey = XsrSemanticId.Parse("launch.account.back-visible");
    public static readonly XsrSemanticId AccountAddVisibleKey = XsrSemanticId.Parse("launch.account.add-visible");
    public static readonly XsrSemanticId InstanceSummaryKey = XsrSemanticId.Parse("launch.instance.summary");
    public static readonly XsrSemanticId InstanceDirectoryKey = XsrSemanticId.Parse("launch.instance.directory");
    public static readonly XsrSemanticId InstanceAvailableKey = XsrSemanticId.Parse("launch.instance.available");
    public static readonly XsrSemanticId SelectedInstanceKey = XsrSemanticId.Parse("launch.selected.instance");
    public static readonly XsrSemanticId ActionLabelKey = XsrSemanticId.Parse("launch.action.label");
    public static readonly XsrSemanticId ActionBusyKey = XsrSemanticId.Parse("launch.action.busy");
    public static readonly XsrSemanticId ActionEnabledKey = XsrSemanticId.Parse("launch.action.enabled");
    public static readonly XsrSemanticId WidgetAboutLabelKey = XsrSemanticId.Parse("launch.widget.about-label");
    public static readonly XsrSemanticId WidgetTriviaLabelKey = XsrSemanticId.Parse("launch.widget.trivia-label");
    public static readonly XsrSemanticId WidgetEchoLabelKey = XsrSemanticId.Parse("launch.widget.echo-label");
    public static readonly XsrSemanticId WidgetMemoryLabelKey = XsrSemanticId.Parse("launch.widget.memory-label");
    public static readonly XsrSemanticId MemorySupportedKey = XsrSemanticId.Parse("launch.memory.supported");
    public static readonly XsrSemanticId MemoryBeforeLaunchKey = XsrSemanticId.Parse("launch.memory.before-launch");
    public static readonly XsrSemanticId MemoryDeepKey = XsrSemanticId.Parse("launch.memory.deep");
    public static readonly XsrSemanticId MemoryAutomaticKey = XsrSemanticId.Parse("launch.memory.automatic");
    public static readonly XsrSemanticId MemoryThresholdKey = XsrSemanticId.Parse("launch.memory.threshold");
    public static readonly XsrSemanticId MemoryThresholdLabelKey = XsrSemanticId.Parse("launch.memory.threshold-label");
    public static readonly XsrSemanticId MemoryUsageKey = XsrSemanticId.Parse("launch.memory.usage");
    public static readonly XsrSemanticId MemoryDetailKey = XsrSemanticId.Parse("launch.memory.detail");
    public static readonly XsrSemanticId MemoryCanCleanKey = XsrSemanticId.Parse("launch.memory.can-clean");

    public static readonly XsrSemanticId WidgetHintKey = XsrSemanticId.Parse("launch.widget.hint");

    // Launching overlay presentation, desktop-owned: services publishes stage tokens and
    // numbers; these cells carry the display strings and visibility the overlay binds to.
    public static readonly XsrSemanticId LaunchingVisibleKey = XsrSemanticId.Parse("launch.launching.visible");
    public static readonly XsrSemanticId LaunchingTitleKey = XsrSemanticId.Parse("launch.launching.title");
    public static readonly XsrSemanticId LaunchingNameKey = XsrSemanticId.Parse("launch.launching.name");
    public static readonly XsrSemanticId LaunchingStageKey = XsrSemanticId.Parse("launch.launching.stage");
    public static readonly XsrSemanticId LaunchingMethodKey = XsrSemanticId.Parse("launch.launching.method");
    public static readonly XsrSemanticId LaunchingPercentKey = XsrSemanticId.Parse("launch.launching.percent");
    public static readonly XsrSemanticId LaunchingSpeedKey = XsrSemanticId.Parse("launch.launching.speed");
    public static readonly XsrSemanticId LaunchingSpeedVisibleKey = XsrSemanticId.Parse("launch.launching.speed-visible");
    public static readonly XsrSemanticId LaunchingHintKey = XsrSemanticId.Parse("launch.launching.hint");
    public static readonly XsrSemanticId LaunchingCancelLabelKey = XsrSemanticId.Parse("launch.launching.cancel-label");

    public static void DeclareState(XsrStateStoreBuilder builder)
    {
        FirstRunState.Declare(builder);
        DesktopAppearancePresentationState.Declare(builder);
        VersionSelectionState.DeclareState(builder);
        SettingsPresentationState.DeclareState(builder);
        ResourcesPresentationState.DeclareState(builder);
        ProcessLogPresentationState.DeclareState(builder);
        WardrobePresentationState.DeclareState(builder);
        SidecarUiPresentationState.Declare(builder);
        builder.Cell<string>(InstanceDirectoryKey, OwnerName);
        ArgumentNullException.ThrowIfNull(builder);
        AccountFormState.DeclareState(builder);
        DesktopFeedbackState.DeclareState(builder);
        TaskBubbleState.DeclareState(builder);
        Nexa.Xsr.Renderer.XsrUiShellWindowState.Declare(builder);
        builder.Cell<string>(ProfileNameKey, OwnerName);
        builder.Cell<string>(ProfileKindKey, OwnerName);
        builder.Cell<bool>(AccountPickerKey, OwnerName);
        builder.Cell<bool>(AccountRosterVisibleKey, OwnerName);
        builder.Cell<bool>(AccountSelectedVisibleKey, OwnerName);
        builder.Cell<bool>(AccountCanReturnKey, OwnerName);
        builder.Cell<string>(AccountHintKey, OwnerName);
        builder.Cell<bool>(AccountHintVisibleKey, OwnerName);
        builder.Cell<bool>(AccountEmptyVisibleKey, OwnerName);
        builder.Cell<string>(AccountTitleKey, OwnerName);
        builder.Cell<string>(AccountTransitionKey, OwnerName);
        builder.Cell<string>(TitleTransitionKey, OwnerName);
        builder.Cell<bool>(TitleRootKey, OwnerName);
        builder.Cell<bool>(TitleSubpageKey, OwnerName);
        builder.Cell<string>(TitleCaptionKey, OwnerName);
        builder.Cell<bool>(InstallNavigationVisibleKey, OwnerName);
        builder.Cell<string>(JavaInstallTitleKey, OwnerName);
        builder.Cell<bool>(AccountBackVisibleKey, OwnerName);
        builder.Cell<bool>(AccountAddVisibleKey, OwnerName);
        builder.Cell<string>(InstanceSummaryKey, OwnerName);
        builder.Cell<bool>(InstanceAvailableKey, OwnerName);
        builder.Cell<string>(SelectedInstanceKey, OwnerName);
        builder.Cell<string>(ActionLabelKey, OwnerName);
        builder.Cell<bool>(ActionEnabledKey, OwnerName);
        builder.Cell<bool>(ActionBusyKey, OwnerName);
        builder.Cell<string>(WidgetAboutLabelKey, OwnerName);
        builder.Cell<string>(WidgetTriviaLabelKey, OwnerName);
        builder.Cell<string>(WidgetEchoLabelKey, OwnerName);
        builder.Cell<string>(WidgetHintKey, OwnerName);
        builder.Cell<string>(WidgetMemoryLabelKey, OwnerName);
        builder.Cell<bool>(MemorySupportedKey, OwnerName);
        builder.Cell<bool>(MemoryAutomaticKey, OwnerName);
        builder.Cell<bool>(MemoryDeepKey, OwnerName);
        builder.Cell<bool>(MemoryBeforeLaunchKey, OwnerName);
        builder.Cell<double>(MemoryThresholdKey, OwnerName);
        builder.Cell<string>(MemoryThresholdLabelKey, OwnerName);
        builder.Cell<string>(MemoryUsageKey, OwnerName);
        builder.Cell<string>(MemoryDetailKey, OwnerName);
        builder.Cell<bool>(MemoryCanCleanKey, OwnerName);

        builder.Cell<bool>(LaunchingVisibleKey, OwnerName);
        builder.Cell<string>(LaunchingTitleKey, OwnerName);
        builder.Cell<string>(LaunchingNameKey, OwnerName);
        builder.Cell<string>(LaunchingStageKey, OwnerName);
        builder.Cell<string>(LaunchingMethodKey, OwnerName);
        builder.Cell<string>(LaunchingPercentKey, OwnerName);
        builder.Cell<string>(LaunchingSpeedKey, OwnerName);
        builder.Cell<bool>(LaunchingSpeedVisibleKey, OwnerName);
        builder.Cell<string>(LaunchingHintKey, OwnerName);
        builder.Cell<string>(LaunchingCancelLabelKey, OwnerName);
    }
}
