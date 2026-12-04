using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Nexa.Desktop.Ui;
using Nexa.Xsr.Renderer;
using Nexa.Xsr.Renderer.Backend.Avalonia;

namespace Nexa.Desktop.Tests;

internal static partial class Program
{
    private static readonly bool[] InstallPreviewThemes = [false, true];
    private static readonly XsrUiSize[] InstallPreviewSizes = [new(1280, 800), new(810, 500)];

    private static int RunNativeInstallPreview(string output) =>
        AvaloniaUiStartupSession.RunApplicationOnMainThread(() => CaptureInstallPreviewAsync(Path.GetFullPath(output)));

    private static async Task<int> CaptureInstallPreviewAsync(string output)
    {
        Directory.CreateDirectory(output);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var startup = await AvaloniaUiStartupSession.StartWithAppearanceAsync([], true,
            new AvaloniaUiStartupAppearance(XsrUiThemeMode.Light, ReducedMotion: true), cancellationToken: timeout.Token);
        await startup.InvokeAsync(() =>
        {
            // Mainland China uses the same Install destination as every other region.
            using var fixture = new LaunchPageFixture(new ImmediateInstanceSource([]), regionalPolicy: new("CN"));
            fixture.Shell.Renderer.ReducedMotion = true;
            var window = new Window { Width = 1280, Height = 800, ShowInTaskbar = false };
            window.Show();
            try
            {
                foreach (bool dark in InstallPreviewThemes)
                {
                    fixture.Shell.Renderer.ColorScheme = new(dark);
                    foreach (var size in InstallPreviewSizes)
                    {
                        Emit(fixture.Intents, "ui.navigation.launch");
                        Emit(fixture.Intents, "ui.navigation.download");
                        var scene = CaptureNativeReviewScene(window, fixture.Shell, size,
                            Path.Combine(output, $"java-install-{(dark ? "dark" : "light")}-{size.Width}.png"));
                        AssertTrue(HasKey(fixture.Shell, scene, "JavaInstallPage"));
                        var start = FindByKey(fixture.Shell, scene, "JavaInstallStart");
                        AssertTrue(start.Rect.X >= 0 && start.Rect.X + start.Rect.Width <= size.Width);
                        AssertTrue(start.Rect.Y >= 0 && start.Rect.Y + start.Rect.Height <= size.Height);
                    }
                }
            }
            finally
            {
                window.Content = null;
                window.Close();
            }
        }, timeout.Token);
        Console.WriteLine("PASS: actual Java installation NXML page under the mainland region, light/dark and 1280x800/810x500 native previews; no external effects.");
        return 0;
    }

    private static XsrUiScene CaptureNativeReviewScene(Window window, XsrUiShell shell, XsrUiSize size, string path)
    {
        window.Width = size.Width; window.Height = size.Height;
        using var surface = new AvaloniaUiSceneSurface(shell) { Width = size.Width, Height = size.Height };
        window.Content = surface;
        surface.Measure(new Size(size.Width, size.Height));
        surface.Arrange(new Rect(0, 0, size.Width, size.Height));
        surface.CommitScene();
        window.UpdateLayout(); surface.UpdateLayout();
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)size.Width, (int)size.Height), new Vector(96, 96));
        bitmap.Render(surface);
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
        window.Content = null;
        return surface.Scene!;
    }
}
