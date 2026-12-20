using System;
using System.Drawing;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpeedExplorer;

internal sealed class ArchiveProgressForm : Form
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Func<IProgress<ArchiveProgress>, CancellationToken, Task> _operation;
    private readonly Label _label = new() { Dock = DockStyle.Top, Height = 44, AutoEllipsis = true };
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Top, Height = 20 };
    private readonly Button _cancel = new() { Text = "Cancel", AutoSize = true };
    private bool _finished;

    public Exception? Error { get; private set; }
    public bool Completed { get; private set; }

    public ArchiveProgressForm(string title, Func<IProgress<ArchiveProgress>, CancellationToken, Task> operation)
    {
        _operation = operation;
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ClientSize = new Size(440, 130);
        var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12) };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 36 };
        buttons.Controls.Add(_cancel);
        panel.Controls.Add(_progress);
        panel.Controls.Add(_label);
        panel.Controls.Add(buttons);
        Controls.Add(panel);
        _cancel.Click += (_, _) => RequestCancellation();
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        var uiProgress = new Progress<ArchiveProgress>(p =>
        {
            if (_finished) return;
            _label.Text = $"{p.Completed} / {p.Total}  {p.EntryName}";
            _progress.Maximum = Math.Max(1, p.Total);
            _progress.Value = Math.Clamp(p.Completed, 0, _progress.Maximum);
        });
        var progress = new ThrottledProgress(uiProgress);
        try
        {
            await Task.Run(() => _operation(progress, _cancellation.Token));
            Completed = true;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Error = ex;
        }
        finally
        {
            _finished = true;
            Close();
        }
    }

    private sealed class ThrottledProgress(IProgress<ArchiveProgress> target) : IProgress<ArchiveProgress>
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _lastReport = -100;

        public void Report(ArchiveProgress value)
        {
            long now = _clock.ElapsedMilliseconds;
            if (now - _lastReport < 100 && value.Completed != value.Total)
                return;
            _lastReport = now;
            target.Report(value);
        }
    }

    private void RequestCancellation()
    {
        _cancel.Enabled = false;
        _label.Text = "Cancelling...";
        _cancellation.Cancel();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_finished)
        {
            e.Cancel = true;
            RequestCancellation();
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _cancellation.Dispose();
        base.Dispose(disposing);
    }
}
