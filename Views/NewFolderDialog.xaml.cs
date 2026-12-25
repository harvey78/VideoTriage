using System.Windows;
using VideoTriage.Localization;

namespace VideoTriage.Views;

public partial class NewFolderDialog : Window
{
    public NewFolderDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => FolderNameTextBox.Focus();
    }

    public string FolderName => FolderNameTextBox.Text.Trim();

    private void OnCreateClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(FolderName))
        {
            MessageBox.Show(
                Loc.T("NewFolderInvalid"),
                Loc.T("NewFolderTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            FolderNameTextBox.Focus();
            return;
        }

        DialogResult = true;
        Close();
    }
}
