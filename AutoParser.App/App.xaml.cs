using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AutoParser.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            var sb = new StringBuilder();
            for (var ex = args.Exception; ex is not null; ex = ex.InnerException)
                sb.AppendLine(ex.GetType().Name + ": " + ex.Message).AppendLine(ex.StackTrace);
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "autoparser-ui-error.txt"), sb.ToString()); } catch { }
            MessageBox.Show(args.Exception.ToString(), "AutoParser — ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        // Отладка вёрстки: AutoParser.exe --uitest <out.png> [папка заявки] — отрендерить окно в файл и выйти.
        // С папкой заявки ждёт окончания обработки, чтобы снять заполненные таблицы.
        var args = Environment.GetCommandLineArgs();
        var i = Array.IndexOf(args, "--uitest");
        if (i >= 0 && args.Length > i + 1)
        {
            System.Windows.RoutedEventHandler loaded = null!;
            loaded = (_, _) =>
            {
                MainWindow.Loaded -= loaded;
                var win = MainWindow;
                var folder = args.Length > i + 2 ? args[i + 2] : null;
                var vm = (ViewModels.MainViewModel)win.DataContext;
                var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(600) };
                var waited = 0;
                timer.Tick += (_, _) =>
                {
                    // С папкой: ждём завершения обработки (до 10 минут); без папки — один тик.
                    if (folder is not null && vm.IsBusy && waited < 1000)
                    {
                        waited++;
                        return;
                    }
                    timer.Stop();
                    const double dpi = 1.5;
                    var bmp = new RenderTargetBitmap((int)(win.ActualWidth * dpi), (int)(win.ActualHeight * dpi), 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
                    bmp.Render(win);
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    using var fs = File.Create(args[i + 1]);
                    enc.Save(fs);
                    Shutdown();
                };
                if (folder is not null) vm.OpenFolder(folder);
                timer.Start();
            };
            MainWindow = new MainWindow();
            MainWindow.Loaded += loaded;
            MainWindow.Show();
        }
    }
}
