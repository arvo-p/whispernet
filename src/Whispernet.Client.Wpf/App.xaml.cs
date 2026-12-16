using System.Windows;
using Whispernet.App.Messaging;

namespace Whispernet.Client.Wpf;

public partial class App : Application
{
    /// <summary>Façade Whispernet partagée par toutes les fenêtres.</summary>
    public WhispernetClientFacade Facade { get; private set; } = null!;

    /// <summary>Service de signature / vérification des messages de salon (DAG causal).</summary>
    public ChatEventService ChatEvents { get; private set; } = null!;

    /// <summary>Service de gouvernance des groupes (demandes d'adhésion, modération).</summary>
    public GroupGovernanceService Governance { get; private set; } = null!;

    /// <summary>Comptes locaux (vérification des signatures reçues du réseau).</summary>
    public AccountService Accounts { get; private set; } = null!;

    /// <summary>Pairs de confiance (doit être branché sur le réseau après le démarrage du runtime).</summary>
    public TrustedpeerService TrustedPeerService { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var accountService = new AccountService();
        var chatEventService = new ChatEventService(accountService);
        var govService = new GroupGovernanceService(accountService);
        var trustedPeerService = new TrustedpeerService(accountService);
        ChatEvents = chatEventService;
        Governance = govService;
        Accounts = accountService;
        TrustedPeerService = trustedPeerService;
        Facade = new WhispernetClientFacade(accountService, govService, chatEventService, trustedPeerService);

        var login = new LoginWindow(Facade);
        MainWindow = login;
        login.Show();
    }
}
