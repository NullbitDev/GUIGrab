// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using UiGifExtractor.Core;

namespace UiGifExtractor;

public partial class App : Application
{
    private bool _isHeadless;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _isHeadless = e.Args.Any(a =>
            a.Equals("--cli", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--self-test", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--smoke-render", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--smoke-render-mask", StringComparison.OrdinalIgnoreCase));

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        MediaLoader.CleanupStaleVideoCaches();

        if (e.Args.Any(a =>
            a.Equals("--cli", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            int code = CliRunner.Run(e.Args);
            Shutdown(code);
            return;
        }

        if (e.Args.Length >= 3 && (e.Args[0].Equals("--smoke-render", StringComparison.OrdinalIgnoreCase) ||
                                   e.Args[0].Equals("--smoke-render-mask", StringComparison.OrdinalIgnoreCase)))
        {
            bool showMask = e.Args[0].Equals("--smoke-render-mask", StringComparison.OrdinalIgnoreCase);
            await RunSmokeRenderAsync(e.Args[1], e.Args[2], showMask);
            return;
        }

        var window = new MainWindow(e.Args);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("DispatcherUnhandledException", e.Exception);
        if (_isHeadless)
        {
            Console.Error.WriteLine(e.Exception.ToString());
            e.Handled = true;
            Shutdown(1);
            return;
        }

        MessageBox.Show(
            $"An unexpected error occurred:\n{e.Exception.Message}\n\nDetails were logged to:\n{AppSettings.CrashLogPath}",
            "GUIGrab",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogCrash("DomainUnhandledException", ex);
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            string dir = Path.GetDirectoryName(AppSettings.CrashLogPath)!;
            Directory.CreateDirectory(dir);
            string entry = $"[{DateTime.UtcNow:O}] {source}\n{ex}\n----------------------------------------\n";
            File.AppendAllText(AppSettings.CrashLogPath, entry);
        }
        catch
        {
            // Never throw inside crash logger
        }
    }

    private async Task RunSmokeRenderAsync(string mediaPath, string outPngPath, bool showMask)
    {
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -3000;
            window.Top = -3000;
            window.Show();

            if (showMask)
            {
                var sampleMasks = new[] { new NormalizedRect(0.24, 0.49, 0.73, 0.46) };
                await window.LoadPathsForSmokeTestAsync(mediaPath, hoverDockVisibleIndex: null, testMasks: sampleMasks);
            }
            else
            {
                await window.LoadPathsForSmokeTestAsync(mediaPath, hoverDockVisibleIndex: 1);
            }
            await Task.Delay(450);
            window.UpdateLayout();

            int w = Math.Max(1, (int)Math.Round(window.ActualWidth));
            int h = Math.Max(1, (int)Math.Round(window.ActualHeight));
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            if (window.Content is Visual rootVisual)
                rtb.Render(rootVisual);
            else
                rtb.Render(window);

            Directory.CreateDirectory(Path.GetDirectoryName(outPngPath)!);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = new FileStream(outPngPath, FileMode.Create, FileAccess.Write))
                encoder.Save(fs);

            window.Close();
            Shutdown(0);
        }
        catch (Exception ex)
        {
            File.WriteAllText(outPngPath + ".error.txt", ex.ToString());
            Shutdown(1);
        }
    }
}
