using Nexa.Desktop.Ui;
using Nexa.Services.Composition;
using Nexa.Services.Files;
using Nexa.Services.Setup;
using Nexa.Xsr.Renderer;
using Nexa.Xsr.State;

namespace Nexa.Desktop.Tests;

internal static partial class Program
{
    private static void FirstRunKeepsDraftsAndCommitsOnlyAtFinish()
    {
        string temp = Path.Combine(Path.GetTempPath(), "nexa-setup-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            foreach (bool finish in new[] { false, true })
            {
                var context = new XsrUiRuntimeContext();
                XsrStateStoreBuilder builder = new(); LaunchPageState.DeclareState(builder);
                var store = builder.Build(context.StateBridge);
                var intents = new DesktopUiIntentSink();
                var shell = NxmlShellComposer.Compose(store, context, intentSink: intents);
                shell.Renderer.ReducedMotion = true;
                string chosen = Path.Combine(temp, finish ? "finish" : "cancel");
                string locator = Path.Combine(temp, "storage.json");
                var service = new FirstRunService(Path.Combine(temp, "initial"), locator);
                bool closed = false;
                using var page = new FirstRunController(shell, intents, store, FirstRunRuntimeComposer.Compose(service), service.Read(), () => Task.FromResult<string?>(chosen), () => closed = true);
                void Click(string command) { Emit(intents, "ui.setup." + command); shell.Render(new(760, 500)); }
                var welcome = shell.Render(new(760, 500));
                var frame = FindByKey(shell, welcome, "SetupFrame").Rect;
                var hero = FindByKey(shell, welcome, "SetupHero").Rect;
                AssertTrue(Math.Abs(hero.Y + hero.Height / 2 - frame.Y - frame.Height / 2) < .5);
                AssertFalse(File.Exists(locator));
                Click("next"); Click("browse"); shell.Render(new(760, 500));
                Click("next");
                AssertEqual(2, page.Step);
                var scene = shell.Render(new(760, 500));
                AssertTrue(FindByKey(shell, scene, "SetupPrivate").Text!.StartsWith('✓'));
                var roomy = shell.Render(new(1000, 640));
                var form = FindByKey(shell, roomy, "SetupForm");
                AssertContains(form.Rect, FindByKey(shell, roomy, "SetupShare").Rect);
                AssertContains(form.Rect, FindByKey(shell, roomy, "SetupPrivate").Rect);
                Click("share"); Click("back");
                scene = shell.Render(new(760, 500));
                AssertEqual(chosen, FindByKey(shell, scene, "SetupPath").Text);
                Click("next"); Click("next");
                scene = shell.Render(new(760, 500));
                AssertTrue(FindByKey(shell, scene, "SetupSummary").Text!.Contains("必要遥测：已启用", StringComparison.Ordinal));
                AssertTrue(FindByKey(shell, scene, "SetupSummary").Text!.Contains("诊断信息：已启用", StringComparison.Ordinal));
                var next = FindByKey(shell, scene, "SetupNext");
                AssertEqual(XsrUiTextAlignment.Center, shell.Tree.GetComponent<XsrUiVisualStyle>(next.Entity)!.TextAlignment);
                AssertTrue(next.Rect.Y + next.Rect.Height <= 500);
                // Hovering the primary action keeps white text on an accent fill instead of the
                // pale secondary tint, which made the enabled button read as disabled.
                foreach (var accent in Enum.GetValues<XsrUiAccent>())
                {
                    shell.Renderer.ColorScheme = new(false, accent);
                    var themed = FindByKey(shell, shell.Render(new(760, 500)), "SetupNext").VisualStyle;
                    AssertTrue(themed.Hover.Alpha == 255 && AppearanceContrast(themed.Foreground, themed.Hover) >= 3);
                }
                shell.Renderer.ColorScheme = default;
                AssertFalse(File.Exists(locator));
                if (finish)
                {
                    Click("next");
                    AssertTrue(SpinWait.SpinUntil(() => { shell.Render(new(760, 500)); return closed; }, TimeSpan.FromSeconds(10)));
                    AssertTrue(page.Completed);
                    AssertEqual(chosen, LauncherStorageLocation.Read(locator));
                }
            }
            AssertFalse(Directory.Exists(Path.Combine(temp, "cancel")));
        }
        finally { Directory.Delete(temp, true); }
    }
}
