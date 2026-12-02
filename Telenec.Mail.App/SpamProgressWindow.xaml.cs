using System.ComponentModel;
using System.Windows;
using Telenec.Mail.App.Services.Mail;

namespace Telenec.Mail.App;

public partial class SpamProgressWindow : Window
{
    private bool _canClose;

    public SpamProgressWindow(string title)
    {
        InitializeComponent();
        OperationTitle.Text = title;
    }

    public void UpdateProgress(SpamOperationProgress progress)
    {
        OperationStatus.Text = progress.Status;
        if (progress.Total is > 0)
        {
            var total = progress.Total.Value;
            var completed = Math.Clamp(progress.Completed, 0, total);

            OperationProgress.Maximum = total;
            OperationProgress.Value = completed;
            OperationProgress.IsIndeterminate = false;
            OperationCount.Text = $"{completed} von {total} Nachrichten bearbeitet";
            OperationCount.Visibility = Visibility.Visible;
        }
        else
        {
            OperationProgress.IsIndeterminate = true;
            OperationCount.Visibility = Visibility.Collapsed;
        }
    }

    public void Finish()
    {
        _canClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_canClose)
        {
            e.Cancel = true;
        }
    }
}
