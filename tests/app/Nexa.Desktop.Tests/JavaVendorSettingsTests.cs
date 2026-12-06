using Nexa.Desktop.Ui;
using Nexa.Xsr.Renderer;

namespace Nexa.Desktop.Tests;

internal static partial class Program
{
    private static void JavaVendorSelectorWrapsInsideNarrowWindow()
    {
        using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]));
        fixture.Shell.Renderer.ReducedMotion = true;
        using var settings = new SettingsPageController(fixture.Shell, fixture.Intents, fixture.Foundation.Queries,
            fixture.Foundation.Commands, fixture.Store, fixture.Feedback);
        fixture.Shell.Stage.Navigation.Replace(settings.Page);
        var scene = fixture.Shell.Render(new(700, 650));
        Emit(fixture.Intents, "ui.settings.section", FindByKey(fixture.Shell, scene, "SettingsNav.java").Entity);
        scene = fixture.Shell.Render(new(700, 650));
        var body = FindByKey(fixture.Shell, scene, "SettingsSections");
        var instanceJava = FindByKey(fixture.Shell, scene, "SettingsInstanceJava.java.runtime");
        AssertTrue(instanceJava.Rect.X + instanceJava.Rect.Width <= body.Rect.X + body.Rect.Width);
        Emit(fixture.Intents, "ui.settings.choice", instanceJava.Entity);
        AssertTrue(SpinWait.SpinUntil(() =>
        {
            scene = fixture.Shell.Render(new(700, 650));
            return FindByKey(fixture.Shell, scene, "SettingsInstanceJava.java.runtime").IsSelected;
        }, TimeSpan.FromSeconds(5)));
        AssertEqual(Nexa.Services.Settings.SettingsPolicySchema.InstanceJavaRuntime,
            fixture.Foundation.Host.SettingsPolicy.Read(new()).Value!.Values.Single(value => value.Key == "java.runtime").Value.Value);
        var selector = FindByKey(fixture.Shell, scene, "SettingsSelector.java.vendor");
        AssertEqual(XsrUiSemanticRole.RadioGroup, selector.Role);
        AssertTrue(selector.Rect.X + selector.Rect.Width <= body.Rect.X + body.Rect.Width);
        // Long vendor lists wrap into rows instead of hiding options behind a horizontal scroll.
        var options = scene.Nodes.Where(node => fixture.Shell.Tree.Name(node.Entity).StartsWith("SettingsOption.java.vendor.", StringComparison.Ordinal)).ToArray();
        AssertEqual(14, options.Length);
        AssertTrue(options.Select(option => option.Rect.Y).Distinct().Count() > 1);
        foreach (var option in options)
        {
            AssertEqual(XsrUiSemanticRole.RadioButton, option.Role);
            AssertTrue(option.Rect.X >= selector.Rect.X - .01 && option.Rect.X + option.Rect.Width <= selector.Rect.X + selector.Rect.Width + .01);
        }
        var last = FindByKey(fixture.Shell, scene, "SettingsOption.java.vendor.Unknown");
        var point = new XsrUiPoint(last.Rect.X + last.Rect.Width / 2, last.Rect.Y + last.Rect.Height / 2);
        AssertTrue(fixture.Shell.Renderer.PointerPressed(point));
        AssertTrue(fixture.Shell.Renderer.PointerReleased(point));
        AssertTrue(SpinWait.SpinUntil(() =>
        {
            fixture.Shell.Render(new(700, 650));
            return fixture.Foundation.Host.SettingsPolicy.Read(new()).Value!.Values.Single(value => value.Key == "java.vendor").Value.Value == "Unknown";
        }, TimeSpan.FromSeconds(5)));
    }
}
