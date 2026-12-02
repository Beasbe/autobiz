using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using AutoParser.App.ViewModels;

namespace AutoParser.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        if (DataContext is MainViewModel vm)
        {
            vm.PropertyChanged += OnVmChanged;
            // AutoParser.exe "<папка заявки>" — открыть сразу.
            var args = Environment.GetCommandLineArgs();
            if (args.Length > 1 && Directory.Exists(args[1]))
                Loaded += (_, _) => vm.OpenFolder(Path.GetFullPath(args[1]));
        }
    }

    /// <summary>Перетащить папку заявки прямо в окно.</summary>
    private void OnWindowDragOver(object sender, DragEventArgs e) => e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (DataContext is MainViewModel vm && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths
            && Directory.Exists(paths[0]))
            vm.OpenFolder(paths[0]);
    }

    /// <summary>После смены превью прокручиваем к подсвеченному фрагменту.</summary>
    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.PreviewImage) || sender is not MainViewModel vm) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var focus = vm.PreviewFocus;
            if (focus.IsEmpty || PreviewImage.ActualWidth <= 0) { PreviewScroll.ScrollToHome(); return; }
            var w = PreviewImage.ActualWidth * Zoom.Value;
            var h = PreviewImage.ActualHeight * Zoom.Value;
            PreviewScroll.ScrollToHorizontalOffset(Math.Max(0, focus.X * w - PreviewScroll.ViewportWidth / 4));
            PreviewScroll.ScrollToVerticalOffset(Math.Max(0, focus.Y * h - PreviewScroll.ViewportHeight / 3));
        });
    }
}
