using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using VideoTriage.ViewModels;

namespace VideoTriage.Views;

public partial class MainWindow : Window
{
    private const int WM_MOUSEWHEEL = 0x020A;
    private readonly MainViewModel _viewModel;
    private HwndSource? _hwndSource;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwndSource = HwndSource.FromVisual(this) as HwndSource;
        _hwndSource?.AddHook(WndProcHook);
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEWHEEL &&
            _viewModel.IsTriageTabSelected &&
            _viewModel.Triage.HasCurrentVideo &&
            !PlayerTriageControl.IsMouseOverSubfolders &&
            !IsDropDownOpenOnFocusedCombo())
        {
            short delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
            if (delta != 0)
            {
                double direction = delta > 0 ? 1.0 : -1.0;
                _viewModel.Triage.SeekByFraction(direction * 0.10);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeOnStartupAsync();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        _hwndSource?.RemoveHook(WndProcHook);
        if (_viewModel.CancelBackgroundOperationCommand.CanExecute(null))
        {
            _viewModel.CancelBackgroundOperationCommand.Execute(null);
        }

        // Synchronously stop LibVLC before closing the window handle.
        _viewModel.Triage.PlayerController.StopAndReleaseAsync().GetAwaiter().GetResult();
    }

    private void OnOpenSettingsClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_viewModel.Settings)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true)
        {
            _viewModel.SaveSettingsAndRefresh();
        }
    }

    private void OnNewSubfolderRequested(object? sender, EventArgs e)
    {
        if (!_viewModel.CreateNewSubfolderCommand.CanExecute("check"))
        {
            MessageBox.Show(
                Localization.Loc.T("SelectRootFirst"),
                Localization.Loc.T("NewFolderTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var dialog = new NewFolderDialog
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true)
        {
            _viewModel.CreateNewSubfolderCommand.Execute(dialog.FolderName);
        }
    }

    private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Only handle triage shortcuts on the Player & Smistamento tab and outside text inputs.
        if (_viewModel.SelectedTabIndex != 0 || IsInputElementFocused())
        {
            return;
        }

        // Ctrl+Z -> Undo last move
        if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (_viewModel.Triage.UndoLastMoveCommand.CanExecute(null))
            {
                e.Handled = true;
                await _viewModel.Triage.UndoLastMoveCommand.ExecuteAsync(null);
            }

            return;
        }

        // Ignore other shortcuts if Ctrl/Alt are held down.
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != ModifierKeys.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                if (_viewModel.Triage.TogglePlayPauseCommand.CanExecute(null))
                {
                    e.Handled = true;
                    _viewModel.Triage.TogglePlayPauseCommand.Execute(null);
                }
                break;

            case Key.Left:
                if (_viewModel.Triage.SeekBackwardCommand.CanExecute(null))
                {
                    e.Handled = true;
                    _viewModel.Triage.SeekBackwardCommand.Execute(null);
                }
                break;

            case Key.Right:
                if (_viewModel.Triage.SeekForwardCommand.CanExecute(null))
                {
                    e.Handled = true;
                    _viewModel.Triage.SeekForwardCommand.Execute(null);
                }
                break;

            case Key.Delete:
                if (_viewModel.Triage.DeleteCurrentToRecycleBinCommand.CanExecute(null))
                {
                    e.Handled = true;
                    await _viewModel.Triage.DeleteCurrentToRecycleBinCommand.ExecuteAsync(null);
                }
                break;

            default:
                int? digit = MapDigitKey(e.Key);
                if (digit.HasValue)
                {
                    e.Handled = true;
                    await _viewModel.Triage.TriggerShortcutAsync(digit.Value);
                }
                break;
        }
    }

    private static int? MapDigitKey(Key key) => key switch
    {
        Key.D1 or Key.NumPad1 => 1,
        Key.D2 or Key.NumPad2 => 2,
        Key.D3 or Key.NumPad3 => 3,
        Key.D4 or Key.NumPad4 => 4,
        Key.D5 or Key.NumPad5 => 5,
        Key.D6 or Key.NumPad6 => 6,
        Key.D7 or Key.NumPad7 => 7,
        Key.D8 or Key.NumPad8 => 8,
        Key.D9 or Key.NumPad9 => 9,
        _ => null
    };

    private static bool IsInputElementFocused()
    {
        IInputElement? focused = Keyboard.FocusedElement;
        return focused is TextBox or PasswordBox || IsDropDownOpenOnFocusedCombo();
    }

    private static bool IsDropDownOpenOnFocusedCombo() =>
        Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }
        || Keyboard.FocusedElement is ComboBoxItem;
}
