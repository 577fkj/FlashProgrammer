using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FlashProgrammer.App;
using FlashProgrammer.Chips;

internal static partial class Program
{
    private static void CheckCatalogSelection(MainWindow main, ChipCatalog catalog, string directory)
    {
        var buses = (ComboBox)main.FindName("BusList");
        var models = (ComboBox)main.FindName("ChipList");
        Check(catalog.SelectableChips.Count == 3185 && buses.Items.Count == 19, "all normalized models and types are available offline");
        Check(!buses.Items.Contains("PROG"), "type selector contains only chip types");
        ChipEntry target = catalog.SelectableChips.Single(chip => chip.Model == "MX25L6433F");
        buses.SelectedItem = target.TypeName;
        Check(models.Items.Contains(target), "type selector includes the normalized model");
        models.SelectedItem = target;
        Pump(main);
        Check(models.SelectedItem == target, "normalized model can be selected offline");

        Exception? failure = null;
        bool seen = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            Window? dialog = main.OwnedWindows.Cast<Window>().SingleOrDefault(window => window.Title == "查找芯片");
            if (dialog is null) return;
            timer.Stop();
            try
            {
                var panel = (DockPanel)dialog.Content;
                DataGrid list = panel.Children.OfType<DataGrid>().Single();
                var search = panel.Children.OfType<Wpf.Ui.Controls.TextBox>().Single();
                Check(list.Items.Count == catalog.SelectableChips.Count, "search includes the complete chip array");
                search.Text = "Opaque flash chip";
                Check(list.Items.Count == 0, "chip search contains only chip entries");
                search.Text = target.Model;
                Check(list.Items.Count == 1 && list.Items.Contains(target), "model search returns one normalized record");
                search.Text = target.IdText;
                Check(list.Items.Contains(target), "ID search includes the normalized record");
                search.Text = "__absent_chip__";
                Check(list.Items.Count == 0, "absent model produces no search results");
                search.Text = target.Model;
                list.SelectedItem = target;
                Capture(dialog, Path.Combine(directory, "catalog-search.png"));
                seen = true;
            }
            catch (Exception error) { failure = error; }
            finally { dialog.DialogResult = seen; }
        };
        try
        {
            timer.Start();
            ((Button)main.FindName("FindChipButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        finally { timer.Stop(); }
        if (failure is not null) throw new InvalidOperationException("Catalog search check failed.", failure);
        Check(seen && models.SelectedItem == target, "search selection retains the chip record");
        Capture(main, Path.Combine(directory, "catalog-selection.png"));
    }
}
