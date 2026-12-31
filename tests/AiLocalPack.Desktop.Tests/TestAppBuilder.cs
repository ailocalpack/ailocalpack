using Avalonia;
using Avalonia.Headless;
using AiLocalPack.Desktop.Tests;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace AiLocalPack.Desktop.Tests;

/// <summary>Runs the real <see cref="App"/> (styles, resources) on the headless platform, with real Skia
/// drawing: the headless geometry stub contains no point, so a click inside a clipped control would never reach it.</summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
