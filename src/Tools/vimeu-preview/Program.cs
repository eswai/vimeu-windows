using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vimeu.Host;

namespace Vimeu.Preview;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                flags[args[i][2..]] = args[i + 1];
                i++;
            }
        }

        string? dic = flags.GetValueOrDefault("dic");
        string? userDir = flags.GetValueOrDefault("user");
        string reading = flags.GetValueOrDefault("reading", "きょうはいいてんきですね");
        string tab = flags.GetValueOrDefault("tab", "words");
        string? snapshot = flags.GetValueOrDefault("snapshot");

#pragma warning disable WPF0001
        var app = new System.Windows.Application
        {
            ThemeMode = ThemeMode.System,
        };
#pragma warning restore WPF0001

        using var engine = new HostEngine(explicitDicPath: dic, explicitUserDir: userDir);
        var window = new AdjustmentWindow(engine, hideOnClose: false);
        window.Loaded += (_, _) =>
        {
            window.SelectTab(tab);
            window.OpenWithReading(reading);
            if (!string.IsNullOrEmpty(snapshot))
            {
                window.Dispatcher.BeginInvoke(() =>
                {
                    RenderToPng(window, snapshot);
                    window.Close();
                }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            }
        };

        return app.Run(window);
    }

    private static void RenderToPng(Window window, string outputPath)
    {
        int w = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }
}
