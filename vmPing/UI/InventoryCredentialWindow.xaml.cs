using System;
using System.Windows;
using vmPing.Classes;

namespace vmPing.UI
{
    public partial class InventoryCredentialWindow : Window
    {
        public WmiCredentials Credentials { get; private set; }

        public InventoryCredentialWindow()
        {
            InitializeComponent();

            DomainBox.Text = Environment.UserDomainName;
            Loaded += (sender, e) =>
            {
                if (UseCurrentUserCheck.IsChecked == true)
                {
                    return;
                }
                UsernameBox.Focus();
            };
        }

        private void UseCurrentUser_Changed(object sender, RoutedEventArgs e)
        {
            var enabled = UseCurrentUserCheck.IsChecked != true;
            DomainBox.IsEnabled = enabled;
            UsernameBox.IsEnabled = enabled;
            PasswordInput.IsEnabled = enabled;
        }

        private void Continue_Click(object sender, RoutedEventArgs e)
        {
            var useCurrentUser = UseCurrentUserCheck.IsChecked == true;

            if (!useCurrentUser && string.IsNullOrWhiteSpace(UsernameBox.Text))
            {
                ShowError("Escriba el usuario WMI o marque 'Usar mi cuenta de Windows'.");
                UsernameBox.Focus();
                return;
            }

            if (!useCurrentUser && PasswordInput.SecurePassword.Length == 0)
            {
                ShowError("Escriba la contraseña WMI. No se guardará en disco.");
                PasswordInput.Focus();
                return;
            }

            var credentials = new WmiCredentials
            {
                UseCurrentUser = useCurrentUser,
                Domain = useCurrentUser || string.IsNullOrWhiteSpace(DomainBox.Text) ? null : DomainBox.Text.Trim(),
                Username = useCurrentUser || string.IsNullOrWhiteSpace(UsernameBox.Text) ? null : UsernameBox.Text.Trim()
            };

            if (!useCurrentUser)
            {
                credentials.Password = PasswordInput.SecurePassword;
            }

            // Limpiar el PasswordBox; la copia SecureString queda en memoria solo para esta sesión.
            PasswordInput.Clear();

            Credentials = credentials;
            DialogResult = true;
        }

        private void ShowError(string message)
        {
            lblError.Text = message;
            lblError.Visibility = Visibility.Visible;
        }
    }
}
