using System.Windows;
using System.Windows.Controls;
using Mosaic.Auth.Wpf.Internal;

namespace Mosaic.Auth.Wpf.Views;

public partial class AccountView : UserControl
{
    private AccountViewModel? Model => DataContext as AccountViewModel;

    public AccountView()
    {
        InitializeComponent();
    }

    public Task InitializeAsync() => Model?.InitializeAsync() ?? Task.CompletedTask;

    private async void OpenMobilePairing(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;

        var pairing = new MobilePairingWindow(model.Auth, model.Pairing) { Owner = Window.GetWindow(this) };
        pairing.ShowDialog();
        if (pairing.IsBound && model.RefreshSessionsCommand.CanExecute(null))
            await model.RefreshSessionsCommand.ExecuteAsync(null);
    }
}
