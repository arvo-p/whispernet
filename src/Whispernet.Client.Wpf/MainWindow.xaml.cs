using System.Windows;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf;

public partial class MainWindow : Window
{
    private readonly WhispernetClientFacade _facade;
    private readonly AccountSession _session;

    public MainWindow(WhispernetClientFacade facade, AccountSession session)
    {
        _facade = facade;
        _session = session;

        InitializeComponent();
        Title = $"Whispernet : {session.Profile.Username}";
    }

    protected override void OnClosed(EventArgs e)
    {
        // On arrête le réseau et on verrouille le compte en quittant.
        _facade.StopMeshRuntime();
        _facade.LockAccount();
        _session.Dispose();
        base.OnClosed(e);
    }
}
