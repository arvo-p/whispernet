using System.Windows;
using Whispernet.App.Messaging;
using Whispernet.Core;

namespace Whispernet.Client.Wpf;

public partial class RegisterWindow : Window
{
    private readonly WhispernetClientFacade _facade;

    /// <summary>Nom du compte créé, lu par la fenêtre de connexion.</summary>
    public string CreatedUsername { get; private set; } = "";

    public RegisterWindow(WhispernetClientFacade facade)
    {
        InitializeComponent();
        _facade = facade;
        PasswordVisibleBox.Visibility = Visibility.Collapsed;
        ConfirmVisibleBox.Visibility = Visibility.Collapsed;
        LoginWindow.LinkPasswordFields(PasswordBox, PasswordVisibleBox);
        LoginWindow.LinkPasswordFields(ConfirmBox, ConfirmVisibleBox);
    }

    private void ShowPasswordCheck_Changed(object sender, RoutedEventArgs e)
    {
        bool show = ShowPasswordCheck.IsChecked == true;
        LoginWindow.ShowPassword(ConfirmBox, ConfirmVisibleBox, show);
        LoginWindow.ShowPassword(PasswordBox, PasswordVisibleBox, show); // en dernier pour garder le focus sur le premier champ
    }

    private async void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        string username = UsernameBox.Text.Trim();

        if (username.Length == 0 || PasswordBox.Password.Length == 0)
        {
            ShowError("Remplissez le nom d'utilisateur et le mot de passe.");
            return;
        }
        if (PasswordBox.Password != ConfirmBox.Password)
        {
            ShowError("Les deux mots de passe ne sont pas identiques.");
            return;
        }

        SetBusy(true);
        try
        {
            // La connexion se fait par nom : on évite deux comptes avec le même nom.
            IReadOnlyList<AccountProfile> accounts = await _facade.ListAccountsAsync();
            if (accounts.Any(a => string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase)))
            {
                ShowError("Ce nom d'utilisateur est déjà pris.");
                return;
            }

            AccountProfile created = await _facade.CreateAccountAsync(username, PasswordBox.Password);

            MessageBox.Show(this, $"Le compte « {created.Username} » a été créé. Vous pouvez vous connecter.",
                "Compte créé", MessageBoxButton.OK, MessageBoxImage.Information);
            CreatedUsername = created.Username;
            DialogResult = true;
        }
        catch (ArgumentException ex)
        {
            // Nom invalide selon Whispernet (vide, plus de 64 caractères, caractères interdits).
            ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError($"Création du compte impossible : {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BackToLogin_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void SetBusy(bool busy)
    {
        CreateButton.IsEnabled = !busy;
        CreateButton.Content = busy ? "Création…" : "Créer le compte";
        if (busy) ErrorText.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
