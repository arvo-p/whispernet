using System.Windows;
using Whispernet.App.Messaging;

namespace Whispernet.Client.Wpf;

public partial class App : Application
{
    /// <summary>Façade Whispernet partagée par toutes les fenêtres.</summary>
    public WhispernetClientFacade Facade { get; private set; } = null!;

    public ChatEventService ChatEvents { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var accountService = new AccountService();
        var chatEventService = new ChatEventService(accountService);
        ChatEvents = chatEventService;
        var govService = new GroupGovernanceService(accountService);
        var trustedPeerService = new TrustedpeerService(accountService);
        Facade = new WhispernetClientFacade(accountService, govService, chatEventService, trustedPeerService);

        var login = new LoginWindow(Facade);
        MainWindow = login;
        login.Show();
    }
}
