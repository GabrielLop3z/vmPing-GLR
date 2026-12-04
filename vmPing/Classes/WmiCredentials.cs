using System;
using System.Security;

namespace vmPing.Classes
{
    /// <summary>
    /// Credenciales WMI que solo viven en memoria durante la sesion actual.
    /// No se guardan en vmPing.xml ni en el codigo.
    /// </summary>
    public sealed class WmiCredentials : IDisposable
    {
        public bool UseCurrentUser { get; set; }
        public string Domain { get; set; }
        public string Username { get; set; }
        public SecureString Password { get; set; }

        public string AccountDisplay
        {
            get
            {
                if (UseCurrentUser)
                {
                    return $"{Environment.UserDomainName}\\{Environment.UserName}";
                }

                var user = Username ?? string.Empty;
                return string.IsNullOrWhiteSpace(Domain) ? user : $"{Domain}\\{user}";
            }
        }

        public void Dispose()
        {
            Password?.Dispose();
            Password = null;
        }
    }

    /// <summary>
    /// Cache de credenciales en memoria para toda la sesion de la aplicacion.
    /// Se limpia manualmente o al cerrar vmPing.
    /// </summary>
    public static class InventoryCredentialStore
    {
        private static WmiCredentials _current;

        public static bool HasCredentials => _current != null;

        public static WmiCredentials Current => _current;

        public static void Set(WmiCredentials credentials)
        {
            Clear();
            _current = credentials;
        }

        public static void Clear()
        {
            _current?.Dispose();
            _current = null;
        }
    }
}
