using System.Windows;
using System.Windows.Input;
using Laqta.Core;

namespace Laqta;

/// <summary>First-run window: downloads FFmpeg when the PC does not have it, then closes.</summary>
public partial class SetupWindow : Window
{
    private CancellationTokenSource? _cts;

    /// <summary>True once FFmpeg is installed and usable.</summary>
    public bool Installed { get; private set; }

    public SetupWindow()
    {
        InitializeComponent();
        FlowDirection = Loc.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        Loaded += async (_, _) => await RunAsync();
        Closed += (_, _) => _cts?.Cancel();
    }

    private async Task RunAsync()
    {
        _cts = new CancellationTokenSource();
        RetryBtn.Visibility = Visibility.Collapsed;
        CancelBtn.Content = Loc.T("S_SetupCancel");
        StatusText.Text = Loc.T("S_SetupConnecting");
        Bar.Value = 0;
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            Bar.Value = p.Total > 0 ? (double)p.Done / p.Total : 0;
            string done = (p.Done / 1048576.0).ToString("0");
            StatusText.Text = p.Total > 0
                ? string.Format(Loc.T("S_SetupProgress"), done, (p.Total / 1048576.0).ToString("0"))
                : string.Format(Loc.T("S_SetupProgressUnknown"), done);
            if (p.Total > 0 && p.Done >= p.Total) StatusText.Text = Loc.T("S_SetupInstalling");
        });
        try
        {
            await FfmpegInstaller.InstallAsync(progress, _cts.Token);
            Installed = true;
            Close();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write("FFmpeg setup failed: " + ex);
            Bar.Value = 0;
            StatusText.Text = Loc.T("S_SetupFailed");
            RetryBtn.Visibility = Visibility.Visible;
            CancelBtn.Content = Loc.T("S_SetupSkip");
        }
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
