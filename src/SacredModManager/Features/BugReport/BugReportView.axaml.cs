using Avalonia.Controls;
using Avalonia.Threading;

namespace SacredModManager.Features.BugReport;

/// <summary>The bug report window drawn over the main window; the first choice gets the focus when it opens (keyboard and controller can then move on).</summary>
public sealed partial class BugReportView : UserControl
{
    private BugReportViewModel? _watched;

    public BugReportView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_watched is not null)
        {
            _watched.PropertyChanged -= OnChanged;
        }

        _watched = DataContext as BugReportViewModel;
        if (_watched is not null)
        {
            _watched.PropertyChanged += OnChanged;
        }
    }

    private void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(BugReportViewModel.IsOpen) && _watched is { IsOpen: true })
        {
            Dispatcher.UIThread.Post(() => this.FindControl<ComboBox>("ExeBox")?.Focus(), DispatcherPriority.Background);
        }
    }
}
