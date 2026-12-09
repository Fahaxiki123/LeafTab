using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using LeafTab.ViewModels;

namespace LeafTab.Views
{
    public partial class UpdateDialog : Window
    {
        private readonly UpdateDialogViewModel _viewModel;

        internal UpdateDialog(UpdateDialogViewModel viewModel)
        {
            _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            InitializeComponent();
            DataContext = _viewModel;
            SourceInitialized += OnSourceInitialized;
            Loaded += OnLoaded;
            Closing += OnClosing;
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero && Environment.OSVersion.Version.Build >= 22000)
                {
                    int pref = 2; // DWMWCP_ROUND
                    DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int));
                }
            }
            catch
            {
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e) =>
            _ = _viewModel.InitializeAsync();

        private void OnClosing(object? sender, CancelEventArgs e)
        {
            _viewModel.CancelActiveOperation();
            _viewModel.Dispose();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    }
}
