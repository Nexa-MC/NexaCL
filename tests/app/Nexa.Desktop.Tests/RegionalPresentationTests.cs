using Nexa.Desktop.Ui;
using Nexa.Services;
using Nexa.Services.Minecraft.Install;
using Nexa.Services.Resources;
using Nexa.Services.Settings;
using Nexa.Xsr;
using Nexa.Xsr.Renderer;
using Nexa.Xsr.Runtime;

namespace Nexa.Desktop.Tests;

internal static partial class Program
{
    private static void RegionalPrimaryNavigationShowsInstallEverywhere()
    {
        foreach (string country in new[] { "CN", "US", "HK", "MO", "TW", "" })
        {
            using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]), regionalPolicy: new(country));
            fixture.Shell.Renderer.ReducedMotion = true;
            var scene = fixture.Shell.Render(new(1000, 800));
            var installId = XsrSemanticId.Parse("navigation.download");
            var install = fixture.Shell.NavigationEntities[installId];
            // The country selects download sources only; it never hides a destination.
            AssertTrue(scene.Nodes.Any(node => node.Entity == install && node.IsEnabled));
            AssertTrue(fixture.Shell.Renderer.Activate(install));
            fixture.Controller.WaitUntilIdle().GetAwaiter().GetResult();
            scene = fixture.Shell.Render(new(1000, 800));
            AssertEqual(installId, fixture.Shell.SelectedNavigationId);
            AssertTrue(HasKey(fixture.Shell, scene, "JavaInstallPage"));
            foreach (string destination in new[] { "launch", "community", "settings" })
                AssertTrue(RegionalVisible(fixture.Shell, fixture.Shell.NavigationEntities[XsrSemanticId.Parse("navigation." + destination)]));
        }
    }

    private static void MainlandInstallUsesJavaInstallationLikeEveryRegion()
    {
        var source = new GuideCatalogSource();
        using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]), regionalPolicy: new("CN"), installSource: source);
        fixture.Shell.Renderer.ReducedMotion = true;
        Emit(fixture.Intents, "ui.install.java");
        fixture.Controller.WaitUntilIdle().GetAwaiter().GetResult();
        var scene = fixture.Shell.Render(new(1280, 800));
        AssertTrue(HasKey(fixture.Shell, scene, "JavaInstallPage"));
        AssertTrue(HasKey(fixture.Shell, scene, "JavaInstallVersionInput"));
        var start = FindByKey(fixture.Shell, scene, "JavaInstallStart");
        AssertEqual("开始安装", start.Text);
        AssertFalse(HasKey(fixture.Shell, scene, "InstallJavaChoice"));
        AssertTrue(SpinWait.SpinUntil(() => Volatile.Read(ref source.Reads) > 0, TimeSpan.FromSeconds(5)));
        AssertEqual(1, fixture.Shell.Stage.Navigation.Depth);
    }

    private sealed class GuideCatalogSource : IInstallCatalogSource
    {
        internal int Reads;
        public Task<IReadOnlyList<InstallCatalogVersion>> GetGamesAsync(CancellationToken token)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult<IReadOnlyList<InstallCatalogVersion>>([]);
        }
        public Task<IReadOnlyList<InstallCatalogVersion>> GetLoadersAsync(InstallLoader loader, string game, CancellationToken token) => GetGamesAsync(token);
    }

    private static void RegionalSettingsHideMainlandFacilitiesAndRestoreSavedPreferences()
    {
        foreach (string country in new[] { "US", "HK", "MO", "TW", "" })
        {
            using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]));
            Apply("network.game-source", "mirrors-first");
            Apply("network.resource-source", "mirrors-first");
            Apply("network.provider-mirror", "false");
            // Interface language and formatting culture cannot enable mainland facilities.
            Apply("general.language", "zh-Hans");
            Apply("general.region", "zh-CN");
            using (var settings = new SettingsPageController(fixture.Shell, fixture.Intents, fixture.Foundation.Queries,
                fixture.Foundation.Commands, fixture.Store, fixture.Feedback, regionalPolicy: new(country)))
            {
                fixture.Shell.Renderer.ReducedMotion = true;
                fixture.Shell.Stage.Navigation.Replace(settings.Page);
                fixture.Shell.Render(new(1000, 800));
                Navigate("network");
                AssertFalse(RegionalFind(fixture.Shell, settings.Page, "SettingsSelector.network.game-source").IsAssigned);
                AssertFalse(RegionalFind(fixture.Shell, settings.Page, "SettingsSelector.network.resource-source").IsAssigned);
                AssertFalse(RegionalFind(fixture.Shell, settings.Page, "SettingsSelector.network.provider-mirror").IsAssigned);
                AssertFalse(RegionalFind(fixture.Shell, settings.Page, "NetworkMirrorResolution").IsAssigned);
                AssertFalse(RegionalFind(fixture.Shell, settings.Page, "NetworkProbe.Action").IsAssigned);
                Navigate("about");
                AssertFalse(RegionalVisible(fixture.Shell, RegionalFind(fixture.Shell, settings.Page, "AboutMainland")));
                AssertTrue(RegionalFind(fixture.Shell, settings.Page, "AboutThanks").IsAssigned);

                void Navigate(string section)
                {
                    Emit(fixture.Intents, "ui.settings.section", RegionalFind(fixture.Shell, settings.Page, "SettingsNav." + section));
                    fixture.Shell.Render(new(1000, 800));
                    AssertEqual(section, settings.SelectedSection);
                }
            }
            using (var mainland = new SettingsPageController(fixture.Shell, fixture.Intents, fixture.Foundation.Queries,
                fixture.Foundation.Commands, fixture.Store, fixture.Feedback, regionalPolicy: new("CN")))
            {
                fixture.Shell.Stage.Navigation.Replace(mainland.Page);
                fixture.Shell.Render(new(1000, 800));
                Emit(fixture.Intents, "ui.settings.section", RegionalFind(fixture.Shell, mainland.Page, "SettingsNav.network"));
                AssertTrue(SpinWait.SpinUntil(() =>
                {
                    fixture.Shell.Render(new(1000, 800));
                    var mirror = RegionalFind(fixture.Shell, mainland.Page, "SettingsOption.network.resource-source.mirrors-first");
                    return mirror.IsAssigned && fixture.Shell.Tree.GetComponent<XsrUiSelection>(mirror)?.IsSelected == true;
                }, TimeSpan.FromSeconds(5)));
                AssertTrue(RegionalFind(fixture.Shell, mainland.Page, "SettingsSelector.network.game-source").IsAssigned);
                var mirrorProvider = RegionalFind(fixture.Shell, mainland.Page, "SettingsOption.network.provider-mirror.false");
                AssertTrue(mirrorProvider.IsAssigned);
                AssertTrue(fixture.Shell.Tree.GetComponent<XsrUiSelection>(mirrorProvider)!.IsSelected);
                AssertFalse(RegionalFind(fixture.Shell, mainland.Page, "NetworkMirrorResolution").IsAssigned);
                Emit(fixture.Intents, "ui.settings.section", RegionalFind(fixture.Shell, mainland.Page, "SettingsNav.about"));
                fixture.Shell.Render(new(1000, 800));
                AssertTrue(RegionalVisible(fixture.Shell, RegionalFind(fixture.Shell, mainland.Page, "AboutMainland")));
            }
            AssertEqual("mirrors-first", Read("network.game-source"));
            AssertEqual("mirrors-first", Read("network.resource-source"));
            AssertEqual("false", Read("network.provider-mirror"));

            string? Read(string key) => fixture.Foundation.Host.SettingsPolicy.Read(new()).Value!.Values.Single(value => value.Key == key).Value.Value;
            void Apply(string key, string value) => AssertTrue(fixture.Foundation.Host.SettingsPolicy.Set(new(key, SettingsLayer.Global,
                new(SettingsOverrideMode.Custom, value))).IsSuccess);
        }
    }

    private static void RegionalResourcesHideMirrorChoicesAndRejectSyntheticIntents()
    {
        foreach (string country in new[] { "CN", "US", "HK", "MO", "TW", "" })
        {
            using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]));
            var queries = new XsrQueryRouterBuilder();
            int searches = 0;
            queries.Register<ResourceSearchQuery, ResourceSearchResult>(ResourceCatalogContract.Search, (_, _) =>
            {
                searches++;
                return ValueTask.FromResult(XsrResult.Success(new ResourceSearchResult([], 0, 0)));
            });
            // A stale/global mirror preference cannot override the independent country policy.
            queries.Register<ResourceNetworkPolicyQuery, ResourceNetworkPolicySnapshot>(ResourceCatalogContract.NetworkPolicy, (_, _) =>
                ValueTask.FromResult(XsrResult.Success(new ResourceNetworkPolicySnapshot("mirrors-first", true, null))));
            using var page = new ResourcesPageController(fixture.Shell, fixture.Intents,
                queries.Build(new NoopDispatchObserver()), fixture.Store, _ => { }, regionalPolicy: new(country));
            fixture.Shell.Renderer.ReducedMotion = true;
            fixture.Shell.Stage.Navigation.Replace(page.Page);
            AssertTrue(SpinWait.SpinUntil(() => { fixture.Shell.Render(new(1000, 800)); return searches == 1; }, TimeSpan.FromSeconds(5)));
            bool mainland = new RegionalPolicy(country).IsMainlandChina;
            AssertEqual(mainland, RegionalVisible(fixture.Shell, page.Find("ResourceNetwork")));
            var selected = fixture.Shell.Tree.GetComponent<XsrUiSegmentedTrack>(page.Find("ResourceNetwork"))!.Selected;
            AssertEqual(page.Find(mainland ? "ResourceNetwork.0" : "ResourceNetwork.1"), selected);
            int previous = searches;
            Emit(fixture.Intents, "ui.resources.action", page.Find("ResourceNetwork.0"));
            fixture.Shell.Render(new(1000, 800));
            AssertEqual(previous, searches);
            AssertEqual(selected, fixture.Shell.Tree.GetComponent<XsrUiSegmentedTrack>(page.Find("ResourceNetwork"))!.Selected);
        }
    }

    private static void RegionalAutomaticOptiFineTabsStayHiddenAndRejectIntents()
    {
        foreach (string country in new[] { "CN", "US", "HK", "MO", "TW", "" })
        {
            using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]), regionalPolicy: new(country));
            fixture.Shell.Renderer.ReducedMotion = true;
            Emit(fixture.Intents, "ui.navigation.download");
            Emit(fixture.Intents, "ui.install.java");
            fixture.Controller.WaitUntilIdle().GetAwaiter().GetResult();
            var scene = fixture.Shell.Render(new(1280, 800));
            AssertTrue(fixture.Shell.Renderer.Activate(FindByKey(fixture.Shell, scene, "CatalogRow:game:1.20.6").Entity));
            fixture.Controller.WaitUntilIdle().GetAwaiter().GetResult();
            fixture.Shell.Render(new(1280, 800));
            Emit(fixture.Intents, "ui.install.loader.forge");
            fixture.Shell.Render(new(1280, 800));
            bool mainland = new RegionalPolicy(country).IsMainlandChina;
            AssertEqual(mainland, IsVisible(fixture.Shell, "JavaOptiFineTab"));
            AssertTrue(IsVisible(fixture.Shell, "JavaForgeTab"));
            if (mainland) continue;
            var pager = fixture.Shell.Tree.GetComponent<XsrUiPager>(FindEntity(fixture.Shell, "JavaInstallPager"))!;
            int before = pager.PageIndex;
            Emit(fixture.Intents, "ui.install.page.optifine", FindEntity(fixture.Shell, "JavaOptiFineTab"));
            Emit(fixture.Intents, "ui.install.loader.optifine", FindEntity(fixture.Shell, "JavaLoaderOptiFine"));
            fixture.Shell.Render(new(1280, 800));
            AssertEqual(before, pager.PageIndex);
            AssertFalse(IsVisible(fixture.Shell, "JavaOptiFineTab"));
            AssertFalse(IsVisible(fixture.Shell, "JavaOptiFinePage"));
            AssertTrue(IsVisible(fixture.Shell, "JavaForgeTab"));
        }
    }

    private static bool RegionalVisible(XsrUiShell shell, XsrUiEntityId entity)
    {
        AssertTrue(entity.IsAssigned);
        // Literal default visibility does not require an XsrUiElement override component.
        return shell.Tree.GetComponent<XsrUiElement>(entity)?.IsVisible ?? true;
    }

    private static XsrUiEntityId RegionalFind(XsrUiShell shell, XsrUiEntityId root, string name)
    {
        XsrUiEntityId result = default;
        shell.Tree.Walk(root, entity => { if (shell.Tree.Name(entity) == name) result = entity; return true; });
        return result;
    }
}
