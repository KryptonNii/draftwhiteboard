using System;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using DraftWhiteboard.Storage;

namespace DraftWhiteboard;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 书写期间尽量避免阻塞式 GC。
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;

        // 硬件加速是 WPF 的默认行为；这里显式声明不降级为软件渲染。
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.Default;

        // 同一个数据目录只允许一个实例，避免两个窗口互相覆盖存档。
        string dir = NotebookStore.ResolveDirectory();
        string tag = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(dir.ToLowerInvariant()))).Substring(0, 16);
        _singleInstance = new Mutex(true, "Whiteboard_" + tag, out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show("DraftWhiteboard 已经在运行。", "DraftWhiteboard", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "whiteboard.log"),
                    DateTime.Now.ToString("s", CultureInfo.InvariantCulture) + "  CRASH  " + args.Exception + Environment.NewLine);
            }
            catch (Exception)
            {
                // 忽略
            }
        };

        var window = new MainWindow(e.Args);
        MainWindow = window;
        window.Show();
    }
}
