using System.Windows.Controls;
using VideoTriage.ViewModels;

namespace VideoTriage.Views;

public partial class DuplicatesView : UserControl
{
    public DuplicatesView()
    {
        InitializeComponent();
    }

    private void OnFilterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainViewModel mainVm ||
            FilterComboBox.SelectedItem is not ComboBoxItem item ||
            item.Tag is not string tag)
        {
            return;
        }

        mainVm.Duplicates.SelectedFilter = tag switch
        {
            "ExactOnly" => DuplicateFilterMode.ExactOnly,
            "SimilarOnly" => DuplicateFilterMode.SimilarOnly,
            _ => DuplicateFilterMode.All
        };
    }
}
