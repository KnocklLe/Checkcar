using System.Windows;

namespace CheckCar.App.Views;

public partial class UpdateSettingsWindow : Window
{
    public UpdateSettingsWindow() => InitializeComponent();

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
