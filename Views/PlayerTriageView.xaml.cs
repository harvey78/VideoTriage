using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VideoTriage.ViewModels;

namespace VideoTriage.Views;

public partial class PlayerTriageView : UserControl
{
    public PlayerTriageView()
    {
        InitializeComponent();
    }

    public event EventHandler? NewSubfolderRequested;

    public bool IsMouseOverSubfolders => SubfoldersScrollViewer.IsMouseOver;

    private PlayerTriageViewModel? ViewModel => DataContext as PlayerTriageViewModel;

    private void OnSeekSliderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not null)
        {
            ViewModel.IsUserSeeking = true;
        }
    }

    private void OnSeekSliderMouseUp(object sender, MouseButtonEventArgs e)
    {
        CommitSliderSeek();
    }

    private void OnSeekSliderLostCapture(object sender, MouseEventArgs e)
    {
        if (ViewModel is { IsUserSeeking: true })
        {
            CommitSliderSeek();
        }
    }

    private void CommitSliderSeek()
    {
        if (ViewModel is null)
        {
            return;
        }

        long targetMs = (long)SeekSlider.Value;
        ViewModel.IsUserSeeking = false;
        ViewModel.CommitSeek(targetMs);
    }

    private void OnSpeedComboDropDownClosed(object? sender, EventArgs e) =>
        Keyboard.ClearFocus();

    private void OnNewSubfolderClicked(object sender, RoutedEventArgs e) =>
        NewSubfolderRequested?.Invoke(this, EventArgs.Empty);
}
