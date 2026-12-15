using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf;

public partial class LoginWindow : Window
{
    private readonly WhispernetClientFacade _facade;

    public LoginWindow(WhispernetClientFacade facade)
    {
        InitializeComponent();
        _facade = facade;
        PasswordVisibleBox.Visibility = Visibility.Collapsed;
        LinkPasswordFields(PasswordBox, PasswordVisibleBox);
    }

    private string Password => PasswordBox.Password;

    // Affiche ou cache le mot de passe : la TextBox (texte visible) et la PasswordBox (texte masqué)
    // sont au même endroit, on montre l'une ou l'autre.
    private void ShowPasswordCheck_Changed(object sender, RoutedEventArgs e) =>
        ShowPassword(PasswordBox, PasswordVisibleBox, ShowPasswordCheck.IsChecked == true);

    internal static void ShowPassword(PasswordBox hidden, TextBox visible, bool show)
    {
        hidden.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        visible.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) { visible.Focus(); visible.CaretIndex = visible.Text.Length; }
        else hidden.Focus();
    }

    // Garde le même texte dans les deux champs, quel que soit celui où l'on tape.
    internal static void LinkPasswordFields(PasswordBox hidden, TextBox visible)
    {
        hidden.PasswordChanged += (_, _) =>
        {
            if (visible.Text != hidden.Password) visible.Text = hidden.Password;
        };
        visible.TextChanged += (_, _) =>
        {
            if (hidden.Password != visible.Text) hidden.Password = visible.Text;
        };
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        string username = UsernameBox.Text.Trim();
        if (username.Length == 0 || Password.Length == 0)
        {
            ShowError("Remplissez le nom d'utilisateur et le mot de passe.");
            return;
        }

        SetBusy(true);
        try
        {
            // Whispernet identifie un compte par son AuthorId : on retrouve le compte à partir du nom.
            IReadOnlyList<AccountProfile> accounts = await _facade.ListAccountsAsync();
            var matches = accounts
                .Where(a => string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matches.Count == 0)
            {
                ShowError("Aucun compte ne porte ce nom d'utilisateur.");
                return;
            }

            AccountSession? session = null;
            foreach (AccountProfile profile in matches)
            {
                try
                {
                    session = await _facade.UnlockAccountAsync(profile.AuthorId, Password);
                    break;
                }
                catch (CryptographicException)
                {
                    // Mauvais mot de passe pour ce compte : on essaie le suivant s'il y en a un.
                }
            }

            if (session is null)
            {
                ShowError("Mot de passe incorrect.");
                PasswordBox.Clear();
                return;
            }

            IReadOnlyList<GroupGovernanceState> groups = await _facade.LoadSavedGroupsAsync();
            await _facade.StartMeshRuntimeAsync(
                WhispernetPaths.GetDataDirectory(), () => groups, forceStandalone: true);

            // Connexion réussie : on ouvre la fenêtre principale et on ferme celle-ci.
            var main = new MainWindow(_facade, session);
            Application.Current.MainWindow = main;
            main.Show();
            Close();
        }
        catch (Exception ex)
        {
            ShowError($"Connexion impossible : {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void CreateAccountLink_Click(object sender, RoutedEventArgs e)
    {
        var register = new RegisterWindow(_facade) { Owner = this };
        if (register.ShowDialog() == true)
        {
            // Le compte vient d'être créé : on pré-remplit le nom d'utilisateur.
            UsernameBox.Text = register.CreatedUsername;
            PasswordBox.Clear();
            ErrorText.Visibility = Visibility.Collapsed;
            PasswordBox.Focus();
        }
    }

    private void SetBusy(bool busy)
    {
        LoginButton.IsEnabled = !busy;
        LoginButton.Content = busy ? "Connexion…" : "Se connecter";
        if (busy) ErrorText.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
