using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;

namespace vmPing.Classes
{
    public class InventoryProgress
    {
        public int Completed { get; set; }
        public int Total { get; set; }
        public string CurrentHost { get; set; }
        public string Message { get; set; }
    }

    public class InventoryCollectionResult
    {
        public List<DeviceInventory> Devices { get; set; } = new List<DeviceInventory>();
        public bool AuthenticationAborted { get; set; }
        public string Message { get; set; }
    }

    public static class InventoryService
    {
        // WMI system queries.
        private const string WmiQueryBios = "SELECT SerialNumber FROM Win32_BIOS";
        private const string WmiQueryProduct = "SELECT Vendor, Name, IdentifyingNumber, UUID FROM Win32_ComputerSystemProduct";
        private const string WmiQuerySystem = "SELECT Manufacturer, Model, Domain, PartOfDomain, TotalPhysicalMemory, NumberOfLogicalProcessors, SystemType, DNSHostName FROM Win32_ComputerSystem";
        private const string WmiQueryOs = "SELECT Caption, Version, BuildNumber, OSArchitecture, LastBootUpTime FROM Win32_OperatingSystem";
        private const string WmiQueryCpu = "SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor";
        private const string WmiQueryMemory = "SELECT Capacity FROM Win32_PhysicalMemory";
        private const string WmiQueryDisk = "SELECT DeviceID, Size, FreeSpace FROM Win32_LogicalDisk WHERE DriveType = 3";
        private const string WmiQueryNet = "SELECT MACAddress, IPAddress, DHCPEnabled FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled = True";

        // SNMP system OIDs.
        private static readonly ObjectIdentifier OidSysDescr = new ObjectIdentifier(".1.3.6.1.2.1.1.1.0");
        private static readonly ObjectIdentifier OidSysObjectId = new ObjectIdentifier(".1.3.6.1.2.1.1.2.0");
        private static readonly ObjectIdentifier OidSysUpTime = new ObjectIdentifier(".1.3.6.1.2.1.1.3.0");
        private static readonly ObjectIdentifier OidSysContact = new ObjectIdentifier(".1.3.6.1.2.1.1.4.0");
        private static readonly ObjectIdentifier OidSysName = new ObjectIdentifier(".1.3.6.1.2.1.1.5.0");
        private static readonly ObjectIdentifier OidSysLocation = new ObjectIdentifier(".1.3.6.1.2.1.1.6.0");
        private static readonly ObjectIdentifier OidIfTable = new ObjectIdentifier(".1.3.6.1.2.1.2.2.1");

        private enum WmiProbeResult
        {
            Ok,
            AccessDenied,
            CredentialsRejected,
            Unreachable
        }

        private sealed class WmiProbeOutcome
        {
            public WmiProbeResult Result { get; set; }
            public string ErrorCode { get; set; }
            public string ErrorMessage { get; set; }
        }

        public static async Task<InventoryCollectionResult> CollectAsync(
            IEnumerable<string> hosts,
            WmiCredentials credentials,
            IProgress<InventoryProgress> progress,
            CancellationToken cancellationToken)
        {
            var hostList = hosts
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .Select(h => h.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var collection = new InventoryCollectionResult();

            if (hostList.Count == 0)
            {
                return collection;
            }

            var aliases = Alias.GetAll();

            // Antes de contactar a todos los equipos, validar las credenciales con unos pocos.
            // Si la cuenta es rechazada se aborta para evitar bloqueos por intentos fallidos.
            bool credentialsValidated = false;
            if (ApplicationOptions.InventoryWmiEnabled)
            {
                progress?.Report(new InventoryProgress
                {
                    Completed = 0,
                    Total = hostList.Count,
                    CurrentHost = string.Empty,
                    Message = "Validando credenciales WMI..."
                });

                // La validación puede tardar varios segundos; no bloquear el hilo de UI.
                var preflight = await Task.Run(() => PreflightWmi(hostList, credentials)).ConfigureAwait(false);
                if (preflight.Result == WmiProbeResult.AccessDenied || preflight.Result == WmiProbeResult.CredentialsRejected)
                {
                    collection.AuthenticationAborted = true;
                    var code = string.IsNullOrWhiteSpace(preflight.ErrorCode) ? string.Empty : $" ({preflight.ErrorCode})";
                    var detail = string.IsNullOrWhiteSpace(preflight.ErrorMessage) ? string.Empty : $": {preflight.ErrorMessage}";
                    var reason = preflight.Result == WmiProbeResult.CredentialsRejected
                        ? "Las credenciales WMI fueron rechazadas"
                        : "WMI rechazó el acceso (credenciales o permisos)";
                    collection.Message = $"{reason}{code}{detail}. Se detuvo la recolección antes de contactar al resto de los equipos para evitar bloqueos de cuenta.";
                    return collection;
                }

                credentialsValidated = preflight.Result == WmiProbeResult.Ok;
            }

            var results = new ConcurrentBag<DeviceInventory>();
            int completed = 0;
            bool authAborted = false;

            using (var authCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var semaphore = new SemaphoreSlim(Math.Max(1, ApplicationOptions.InventoryConcurrency)))
            {
                var tasks = hostList.Select(async host =>
                {
                    try
                    {
                        await semaphore.WaitAsync(authCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        if (authCts.IsCancellationRequested)
                        {
                            return;
                        }

                        progress?.Report(new InventoryProgress
                        {
                            Completed = completed,
                            Total = hostList.Count,
                            CurrentHost = host,
                            Message = "Consultando..."
                        });

                        var device = await Task.Run(() => CollectHost(host, credentials, aliases), authCts.Token).ConfigureAwait(false);
                        results.Add(device);

                        // Si no se pudo validar previamente y un equipo rechaza la cuenta,
                        // detener el resto para no acumular inicios de sesión fallidos.
                        // Un acceso denegado con SNMP exitoso puede ser un permiso WMI, no una cuenta inválida.
                        var snmpSucceeded = device.Source != null &&
                            device.Source.IndexOf("SNMP", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!credentialsValidated &&
                            (device.CredentialsRejected || (device.AccessDenied && !snmpSucceeded)))
                        {
                            authAborted = true;
                            authCts.Cancel();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancellation requested, stop processing.
                    }
                    finally
                    {
                        Interlocked.Increment(ref completed);
                        semaphore.Release();
                        progress?.Report(new InventoryProgress
                        {
                            Completed = completed,
                            Total = hostList.Count,
                            CurrentHost = host,
                            Message = "Finalizado"
                        });
                    }
                }).ToList();

                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Partial results are still returned.
                }
            }

            collection.Devices = results.OrderBy(r => r.Host, StringComparer.OrdinalIgnoreCase).ToList();

            if (authAborted)
            {
                collection.AuthenticationAborted = true;
                collection.Message = "Se detuvo la recolección porque un equipo rechazó las credenciales WMI. No se contactaron los equipos restantes.";
            }

            return collection;
        }

        private static WmiProbeOutcome PreflightWmi(IList<string> hosts, WmiCredentials credentials)
        {
            // Probar hasta 3 equipos para distinguir "cuenta rechazada" de "equipo apagado".
            var attempts = Math.Min(3, hosts.Count);
            WmiProbeOutcome firstFailure = null;
            WmiProbeOutcome accessDenied = null;
            WmiProbeOutcome credentialsRejected = null;

            for (var i = 0; i < attempts; i++)
            {
                var probe = TryConnectWmiTimed(hosts[i], credentials);
                if (probe.Result == WmiProbeResult.Ok)
                {
                    return probe;
                }

                if (probe.Result == WmiProbeResult.CredentialsRejected && credentialsRejected == null)
                {
                    credentialsRejected = probe;
                }

                if (probe.Result == WmiProbeResult.AccessDenied && accessDenied == null)
                {
                    accessDenied = probe;
                }

                if (firstFailure == null)
                {
                    firstFailure = probe;
                }
            }

            return credentialsRejected ?? accessDenied ?? firstFailure ?? new WmiProbeOutcome
            {
                Result = WmiProbeResult.Unreachable,
                ErrorMessage = "No se pudo validar la conexión WMI."
            };
        }

        private static WmiProbeOutcome TryConnectWmiTimed(string host, WmiCredentials credentials)
        {
            WmiProbeOutcome outcome = null;
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    outcome = TryConnectWmi(host, credentials);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            })
            {
                IsBackground = true
            };

            thread.Start();
            if (!thread.Join(GetWmiTimeout()))
            {
                return new WmiProbeOutcome
                {
                    Result = WmiProbeResult.Unreachable,
                    ErrorCode = "TIMEOUT",
                    ErrorMessage = "Tiempo de espera agotado al conectar por WMI."
                };
            }

            if (error != null)
            {
                return new WmiProbeOutcome
                {
                    Result = WmiProbeResult.Unreachable,
                    ErrorCode = GetErrorCode(error),
                    ErrorMessage = DescribeException(error)
                };
            }

            return outcome ?? new WmiProbeOutcome
            {
                Result = WmiProbeResult.Unreachable,
                ErrorMessage = "No se pudo validar la conexión WMI."
            };
        }

        private static WmiProbeOutcome TryConnectWmi(string host, WmiCredentials credentials)
        {
            try
            {
                var options = BuildConnectionOptions(credentials, host);
                var scope = new ManagementScope($@"\\{host}\root\cimv2", options);
                scope.Connect();
                if (scope.IsConnected)
                {
                    return new WmiProbeOutcome { Result = WmiProbeResult.Ok };
                }

                return new WmiProbeOutcome
                {
                    Result = WmiProbeResult.Unreachable,
                    ErrorMessage = "No se pudo establecer la conexión WMI."
                };
            }
            catch (Exception ex)
            {
                return new WmiProbeOutcome
                {
                    Result = IsCredentialsRejected(ex)
                        ? WmiProbeResult.CredentialsRejected
                        : IsAccessDenied(ex) ? WmiProbeResult.AccessDenied : WmiProbeResult.Unreachable,
                    ErrorCode = GetErrorCode(ex),
                    ErrorMessage = DescribeException(ex)
                };
            }
        }

        private static DeviceInventory CreateInventory(string host, IDictionary<string, string> aliases)
        {
            var inventory = new DeviceInventory
            {
                Host = host,
                Source = "Sin datos",
                CollectedUtc = DateTime.UtcNow
            };

            var aliasKey = host?.ToLowerInvariant();
            if (aliasKey != null && aliases != null && aliases.TryGetValue(aliasKey, out var alias))
            {
                inventory.Alias = alias;
            }

            return inventory;
        }

        private static DeviceInventory CollectHost(string host, WmiCredentials credentials, IDictionary<string, string> aliases)
        {
            var inventory = CreateInventory(host, aliases);
            bool wmiOk = false;
            bool snmpOk = false;

            if (ApplicationOptions.InventoryWmiEnabled)
            {
                var wmiInventory = CreateInventory(host, aliases);
                wmiOk = CollectWmiTimed(host, credentials, wmiInventory, out var wmiTimedOut);
                if (wmiTimedOut)
                {
                    inventory.TimedOut = true;
                    inventory.ErrorCode = "TIMEOUT";
                    inventory.ErrorMessage = $"WMI: no respondió en {ApplicationOptions.InventoryTimeoutSeconds} s. Verifique RPC (135 y puertos dinámicos 49152-65535).";
                }
                else
                {
                    inventory = wmiInventory;
                }
            }

            // SNMP solo como respaldo cuando WMI no respondió (PCs normalmente no exponen SNMP).
            if (!wmiOk && ApplicationOptions.InventorySnmpEnabled)
            {
                snmpOk = CollectSnmp(host, inventory);
            }

            inventory.IsReachable = wmiOk || snmpOk;
            inventory.Source = (wmiOk && snmpOk) ? "WMI + SNMP" : wmiOk ? "WMI" : snmpOk ? "SNMP" : "Sin datos";

            if (!inventory.IsReachable)
            {
                if (!ApplicationOptions.InventoryWmiEnabled && !ApplicationOptions.InventorySnmpEnabled)
                {
                    inventory.ErrorMessage = "WMI y SNMP están deshabilitados en Opciones > Inventario.";
                }
                else if (inventory.AccessDenied)
                {
                    if (string.IsNullOrWhiteSpace(inventory.ErrorMessage))
                    {
                        inventory.ErrorMessage = "Sin permisos WMI. La cuenta no puede iniciar sesión en el equipo.";
                    }
                }
                else if (string.IsNullOrWhiteSpace(inventory.ErrorMessage))
                {
                    inventory.ErrorMessage = "No se pudo obtener información. Verifique que el equipo esté encendido y accesible, y que las credenciales o community SNMP sean correctas.";
                }
            }

            return inventory;
        }

        #region WMI

        private static ConnectionOptions BuildConnectionOptions(WmiCredentials credentials, string host)
        {
            var options = new ConnectionOptions
            {
                Timeout = GetWmiTimeout(),
                Authentication = AuthenticationLevel.PacketPrivacy
            };

            // Windows no permite credenciales explícitas para una conexión WMI local;
            // en ese caso se usan las credenciales del proceso actual.
            if (!IsLocalHost(host) && credentials != null && !credentials.UseCurrentUser)
            {
                var username = credentials.Username?.Trim();
                var domain = credentials.Domain?.Trim();
                if (!string.IsNullOrEmpty(username))
                {
                    options.Username = username.Contains("\\") || string.IsNullOrEmpty(domain)
                        ? username
                        : $"{domain}\\{username}";
                    options.SecurePassword = credentials.Password;
                }
            }

            return options;
        }

        private static bool IsLocalHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
                host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("::1", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!IPAddress.TryParse(host, out var address))
            {
                return false;
            }

            if (IPAddress.IsLoopback(address))
            {
                return true;
            }

            try
            {
                return Dns.GetHostAddresses(Dns.GetHostName()).Any(a => a.Equals(address));
            }
            catch
            {
                return false;
            }
        }

        private static bool CollectWmiTimed(string host, WmiCredentials credentials, DeviceInventory inventory, out bool timedOut)
        {
            timedOut = false;
            var result = false;
            Exception error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    result = CollectWmi(host, credentials, inventory);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            })
            {
                IsBackground = true
            };

            thread.Start();
            if (!thread.Join(GetWmiTimeout()))
            {
                timedOut = true;
                return false;
            }

            if (error != null)
            {
                SetInventoryError(inventory, error, "WMI");
                return false;
            }

            return result;
        }

        private static bool CollectWmi(string host, WmiCredentials credentials, DeviceInventory inventory)
        {
            ManagementScope scope;
            try
            {
                var options = BuildConnectionOptions(credentials, host);
                scope = new ManagementScope($@"\\{host}\root\cimv2", options);
                scope.Connect();
                if (!scope.IsConnected)
                {
                    SetInventoryError(inventory, new System.TimeoutException("No se pudo establecer la conexión WMI."), "Conexión WMI");
                    return false;
                }
            }
            catch (Exception ex)
            {
                SetInventoryError(inventory, ex, "Conexión WMI");
                return false;
            }

            var data = new Dictionary<string, Dictionary<string, object>>();

            var queries = new Dictionary<string, Tuple<string, string[]>>
            {
                ["bios"] = Tuple.Create(WmiQueryBios, new[] { "SerialNumber" }),
                ["product"] = Tuple.Create(WmiQueryProduct, new[] { "Vendor", "Name", "IdentifyingNumber", "UUID" }),
                ["system"] = Tuple.Create(WmiQuerySystem, new[] { "Manufacturer", "Model", "Domain", "TotalPhysicalMemory", "NumberOfLogicalProcessors", "SystemType", "DNSHostName" }),
                ["os"] = Tuple.Create(WmiQueryOs, new[] { "Caption", "Version", "BuildNumber", "OSArchitecture", "LastBootUpTime" }),
                ["cpu"] = Tuple.Create(WmiQueryCpu, new[] { "Name", "NumberOfCores", "NumberOfLogicalProcessors" })
            };

            var anyData = false;
            var stop = false;

            foreach (var query in queries)
            {
                try
                {
                    var values = QueryWmiFirst(scope, query.Value.Item1, query.Value.Item2);
                    if (values != null)
                    {
                        data[query.Key] = values;
                        anyData = true;
                    }
                }
                catch (Exception ex)
                {
                    SetInventoryError(inventory, ex, $"Consulta {query.Key}");
                    if (IsConnectionFailure(ex) || IsAccessDenied(ex))
                    {
                        stop = true;
                        break;
                    }
                }
            }

            // Sistema.
            inventory.Manufacturer = Clean(WmiValue(data, "system", "Manufacturer"));
            inventory.Model = Clean(WmiValue(data, "system", "Model"));
            inventory.Domain = Clean(WmiValue(data, "system", "Domain"));
            inventory.DnsHostname = Clean(WmiValue(data, "system", "DNSHostName"));
            inventory.SystemType = Clean(WmiValue(data, "system", "SystemType"));
            inventory.CpuLogicalProcessors = ToInt(WmiValue(data, "system", "NumberOfLogicalProcessors"));
            var totalMemory = ToDouble(WmiValue(data, "system", "TotalPhysicalMemory"));
            inventory.TotalRamGB = Math.Round(totalMemory / 1024.0 / 1024.0 / 1024.0, 1);

            // BIOS / producto (serial, uuid).
            inventory.Manufacturer = string.IsNullOrEmpty(inventory.Manufacturer)
                ? Clean(WmiValue(data, "product", "Vendor"))
                : inventory.Manufacturer;
            inventory.Model = string.IsNullOrEmpty(inventory.Model)
                ? Clean(WmiValue(data, "product", "Name"))
                : inventory.Model;
            inventory.SerialNumber = Clean(WmiValue(data, "product", "IdentifyingNumber"));
            inventory.Uuid = Clean(WmiValue(data, "product", "UUID"));
            if (string.IsNullOrEmpty(inventory.SerialNumber))
            {
                inventory.SerialNumber = Clean(WmiValue(data, "bios", "SerialNumber"));
            }

            // OS.
            inventory.OsCaption = Clean(WmiValue(data, "os", "Caption"));
            inventory.OsVersion = Clean(WmiValue(data, "os", "Version"));
            inventory.OsBuildNumber = Clean(WmiValue(data, "os", "BuildNumber"));
            inventory.OsArchitecture = Clean(WmiValue(data, "os", "OSArchitecture"));
            inventory.LastBootUpTime = Clean(WmiValue(data, "os", "LastBootUpTime"));

            // CPU.
            inventory.CpuName = Clean(WmiValue(data, "cpu", "Name"));
            inventory.CpuCores = ToInt(WmiValue(data, "cpu", "NumberOfCores"));
            if (inventory.CpuLogicalProcessors <= 0)
            {
                inventory.CpuLogicalProcessors = ToInt(WmiValue(data, "cpu", "NumberOfLogicalProcessors"));
            }

            // RAM (sum of sticks).
            if (!stop)
            {
                try
                {
                    using (var searcher = CreateSearcher(scope, WmiQueryMemory))
                    using (var collection = searcher.Get())
                    {
                        var capacities = collection.Cast<ManagementObject>()
                            .Select(m => ToDouble(m["Capacity"]))
                            .ToList();
                        if (inventory.TotalRamGB <= 0)
                        {
                            inventory.TotalRamGB = Math.Round(capacities.Sum() / 1024.0 / 1024.0 / 1024.0, 1);
                        }
                        inventory.RamSlots = capacities.Count;
                        anyData = true;
                    }
                }
                catch (Exception ex)
                {
                    SetInventoryError(inventory, ex, "Consulta memoria");
                    stop = IsConnectionFailure(ex) || IsAccessDenied(ex);
                }
            }

            // Disks.
            if (!stop)
            {
                try
                {
                    using (var searcher = CreateSearcher(scope, WmiQueryDisk))
                    using (var collection = searcher.Get())
                    {
                        foreach (var disk in collection.Cast<ManagementObject>())
                        {
                            inventory.Disks.Add(new DiskInfo
                            {
                                Label = Clean(disk["DeviceID"]),
                                SizeGB = Math.Round(ToDouble(disk["Size"]) / 1024.0 / 1024.0 / 1024.0, 1),
                                FreeGB = Math.Round(ToDouble(disk["FreeSpace"]) / 1024.0 / 1024.0 / 1024.0, 1)
                            });
                        }
                        anyData = true;
                    }
                }
                catch (Exception ex)
                {
                    SetInventoryError(inventory, ex, "Consulta discos");
                    stop = IsConnectionFailure(ex) || IsAccessDenied(ex);
                }
            }

            // Network.
            if (!stop)
            {
                try
                {
                    using (var searcher = CreateSearcher(scope, WmiQueryNet))
                    using (var collection = searcher.Get())
                    {
                        var macs = new List<string>();
                        var ipv4 = new List<string>();
                        var ipv6 = new List<string>();
                        string dhcp = null;

                        foreach (var adapter in collection.Cast<ManagementObject>())
                        {
                            var mac = Clean(adapter["MACAddress"]);
                            if (!string.IsNullOrEmpty(mac))
                            {
                                macs.Add(mac);
                            }

                            var addresses = ToStringArray(adapter["IPAddress"]);
                            ipv4.AddRange(addresses.Where(ip => ip.Contains(".")));
                            ipv6.AddRange(addresses.Where(ip => ip.Contains(":")));

                            if (dhcp == null)
                            {
                                var dhcpValue = adapter["DHCPEnabled"];
                                dhcp = dhcpValue == null ? null : Convert.ToBoolean(dhcpValue) ? "Sí" : "No";
                            }
                        }

                        inventory.MacAddresses = string.Join(", ", macs);
                        inventory.Ipv4 = string.Join(", ", ipv4.Distinct());
                        inventory.Ipv6 = string.Join(", ", ipv6.Distinct());
                        inventory.DhcpEnabled = dhcp;
                        anyData = true;
                    }
                }
                catch (Exception ex)
                {
                    SetInventoryError(inventory, ex, "Consulta red");
                }
            }

            if (!anyData && string.IsNullOrWhiteSpace(inventory.ErrorMessage))
            {
                SetInventoryError(inventory, new System.TimeoutException("No se obtuvo respuesta de las consultas WMI."), "WMI");
            }

            return anyData;
        }

        private static TimeSpan GetWmiTimeout()
        {
            return TimeSpan.FromSeconds(Math.Max(1, ApplicationOptions.InventoryTimeoutSeconds));
        }

        private static EnumerationOptions BuildEnumerationOptions()
        {
            return new EnumerationOptions { Timeout = GetWmiTimeout() };
        }

        private static ManagementObjectSearcher CreateSearcher(ManagementScope scope, string query)
        {
            return new ManagementObjectSearcher(scope, new ObjectQuery(query), BuildEnumerationOptions());
        }

        private static Dictionary<string, object> QueryWmiFirst(ManagementScope scope, string query, string[] properties)
        {
            using (var searcher = CreateSearcher(scope, query))
            using (var collection = searcher.Get())
            {
                var first = collection.Cast<ManagementObject>().FirstOrDefault();
                if (first == null)
                {
                    return null;
                }

                var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in properties)
                {
                    try
                    {
                        values[property] = first[property];
                    }
                    catch
                    {
                        values[property] = null;
                    }
                }
                return values;
            }
        }

        private static object WmiValue(IDictionary<string, Dictionary<string, object>> data, string className, string property)
        {
            return data.TryGetValue(className, out var values) && values.TryGetValue(property, out var value)
                ? value
                : null;
        }

        private static bool IsAccessDenied(Exception ex)
        {
            if (ex == null)
            {
                return false;
            }

            if (ex is UnauthorizedAccessException)
            {
                return true;
            }

            if (HasErrorCode(ex,
                0x80070005u, // ERROR_ACCESS_DENIED
                0x8007052Eu, // ERROR_LOGON_FAILURE
                0x80070532u, // ERROR_PASSWORD_EXPIRED
                0x80070533u, // ERROR_ACCOUNT_DISABLED
                0x80070775u, // ERROR_ACCOUNT_LOCKED_OUT
                0x80041003u)) // WBEM_E_ACCESS_DENIED
            {
                return true;
            }

            // Algunos proveedores devuelven mensajes localizados sin un HRESULT
            // de autenticación reconocible. Tratarlos como acceso denegado evita
            // seguir intentando credenciales inválidas en el resto de los equipos.
            var message = ex.Message ?? string.Empty;
            var authMarkers = new[]
            {
                "access is denied", "access denied", "acceso denegado",
                "logon failure", "logon", "inicio de sesión", "iniciar sesión",
                "user name or password", "nombre de usuario o la contraseña",
                "password is incorrect", "contraseña", "bad password",
                "account is locked out", "cuenta bloqueada",
                "account is disabled", "cuenta deshabilitada",
                "password has expired", "contraseña ha expirado",
                "credentials", "credenciales", "not authorized", "no autorizado",
                "not allowed", "privilege", "privilegio"
            };

            if (authMarkers.Any(marker => message.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            return ex.InnerException != null && IsAccessDenied(ex.InnerException);
        }

        private static bool IsCredentialsRejected(Exception ex)
        {
            if (ex == null)
            {
                return false;
            }

            if (HasErrorCode(ex,
                0x8007052Eu, // ERROR_LOGON_FAILURE
                0x80070532u, // ERROR_PASSWORD_EXPIRED
                0x80070533u, // ERROR_ACCOUNT_DISABLED
                0x80070775u)) // ERROR_ACCOUNT_LOCKED_OUT
            {
                return true;
            }

            var message = ex.Message ?? string.Empty;
            var authMarkers = new[]
            {
                "logon failure", "logon failed", "user name or password", "username or password",
                "password is incorrect", "bad password", "account is locked out",
                "account is disabled", "password has expired",
                "nombre de usuario o la contraseña", "usuario o la contraseña",
                "contraseña no son correctos", "contraseña es incorrecta", "contraseña incorrecta",
                "cuenta bloqueada", "cuenta deshabilitada", "contraseña ha expirado"
            };

            if (authMarkers.Any(marker => message.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            return ex.InnerException != null && IsCredentialsRejected(ex.InnerException);
        }

        private static bool IsTimeout(Exception ex)
        {
            if (ex is System.TimeoutException)
            {
                return true;
            }

            if (HasErrorCode(ex, 0x800705B4u)) // ERROR_TIMEOUT
            {
                return true;
            }

            var message = (ex?.Message ?? string.Empty).ToLowerInvariant();
            return message.Contains("timed out") ||
                   message.Contains("time-out") ||
                   message.Contains("timeout") ||
                   message.Contains("tiempo de espera");
        }

        private static bool IsConnectionFailure(Exception ex)
        {
            if (IsTimeout(ex))
            {
                return true;
            }

            if (HasErrorCode(ex,
                0x800706BAu, // RPC_S_SERVER_UNAVAILABLE
                0x800706BEu, // RPC_S_CALL_FAILED
                0x800706BFu, // RPC_S_CALL_FAILED_DNE
                0x80070035u, // ERROR_BAD_NETPATH
                0x80070040u)) // ERROR_NETNAME_DELETED
            {
                return true;
            }

            var message = (ex?.Message ?? string.Empty).ToLowerInvariant();
            return message.Contains("rpc server is unavailable") ||
                   message.Contains("servidor rpc no está disponible") ||
                   message.Contains("network path") ||
                   message.Contains("ruta de red");
        }

        private static bool HasErrorCode(Exception ex, params uint[] codes)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is ManagementException management)
                {
                    var status = unchecked((uint)(int)management.ErrorCode);
                    if (codes.Contains(status))
                    {
                        return true;
                    }
                }

                if (current is System.Runtime.InteropServices.COMException com)
                {
                    var code = unchecked((uint)com.HResult);
                    if (codes.Contains(code))
                    {
                        return true;
                    }
                }

                if (current is UnauthorizedAccessException)
                {
                    var code = unchecked((uint)current.HResult);
                    if (codes.Contains(code))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static string GetErrorCode(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is ManagementException management)
                {
                    var status = unchecked((uint)(int)management.ErrorCode);
                    if (status != 0)
                    {
                        return $"0x{status:X8}";
                    }
                }

                if (current is System.Runtime.InteropServices.COMException com)
                {
                    var code = unchecked((uint)com.HResult);
                    if (code != 0)
                    {
                        return $"0x{code:X8}";
                    }
                }

                if (current is UnauthorizedAccessException)
                {
                    var code = unchecked((uint)current.HResult);
                    if (code != 0)
                    {
                        return $"0x{code:X8}";
                    }
                }

                if (current is System.TimeoutException)
                {
                    return "TIMEOUT";
                }
            }

            return null;
        }

        private static string DescribeException(Exception ex)
        {
            if (ex == null)
            {
                return "Error desconocido.";
            }

            var message = ex.Message;
            if (string.IsNullOrWhiteSpace(message) && ex.InnerException != null)
            {
                message = ex.InnerException.Message;
            }

            return string.IsNullOrWhiteSpace(message) ? ex.GetType().Name : message.Trim();
        }

        private static void SetInventoryError(DeviceInventory inventory, Exception ex, string stage, string fallbackCode = null)
        {
            if (inventory == null)
            {
                return;
            }

            var code = GetErrorCode(ex) ?? fallbackCode;
            if (!string.IsNullOrWhiteSpace(code))
            {
                inventory.ErrorCode = code;
            }

            var message = DescribeException(ex);
            if (!string.IsNullOrWhiteSpace(stage))
            {
                message = $"{stage}: {message}";
            }

            inventory.ErrorMessage = message;
            inventory.AccessDenied = inventory.AccessDenied || IsAccessDenied(ex);
            inventory.CredentialsRejected = inventory.CredentialsRejected || IsCredentialsRejected(ex);
            inventory.TimedOut = inventory.TimedOut || IsTimeout(ex);
        }

        #endregion

        #region SNMP

        private static bool CollectSnmp(string host, DeviceInventory inventory)
        {
            try
            {
                var address = ResolveAddress(host);
                if (address == null)
                {
                    SetSnmpError(inventory, new Exception("No se pudo resolver el nombre del equipo a una dirección IP."));
                    return false;
                }

                var endpoint = new IPEndPoint(address, ApplicationOptions.InventorySnmpPort);
                var community = new OctetString(ApplicationOptions.InventorySnmpCommunity ?? "public");
                var timeout = Math.Max(1000, ApplicationOptions.InventoryTimeoutSeconds * 1000);

                var variables = new List<Variable>
                {
                    new Variable(OidSysName),
                    new Variable(OidSysDescr),
                    new Variable(OidSysObjectId),
                    new Variable(OidSysUpTime),
                    new Variable(OidSysContact),
                    new Variable(OidSysLocation)
                };

                var reply = Messenger.Get(VersionCode.V2, endpoint, community, variables, timeout);
                if (reply == null || reply.Count == 0)
                {
                    SetSnmpError(inventory, new System.TimeoutException("SNMP no devolvió datos."));
                    return false;
                }

                var map = reply.ToDictionary(v => v.Id.ToString(), v => v.Data);

                inventory.SnmpSysName = Decode(map, OidSysName.ToString());
                inventory.SnmpSysDescr = Decode(map, OidSysDescr.ToString());
                inventory.SnmpSysObjectId = Decode(map, OidSysObjectId.ToString());
                inventory.SnmpUptime = Decode(map, OidSysUpTime.ToString());
                inventory.SnmpContact = Decode(map, OidSysContact.ToString());
                inventory.SnmpLocation = Decode(map, OidSysLocation.ToString());

                CollectSnmpInterfaces(endpoint, community, timeout, inventory);
                return true;
            }
            catch (Exception ex)
            {
                SetSnmpError(inventory, ex);
                return false;
            }
        }

        private static IPAddress ResolveAddress(string host)
        {
            if (IPAddress.TryParse(host, out var address))
            {
                return address;
            }

            try
            {
                return Dns.GetHostAddresses(host)
                    .OrderByDescending(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static void SetSnmpError(DeviceInventory inventory, Exception ex)
        {
            if (inventory == null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(inventory.ErrorMessage))
            {
                SetInventoryError(inventory, ex, "SNMP", "SNMP");
            }
            else
            {
                inventory.ErrorMessage = $"{inventory.ErrorMessage} | SNMP: {DescribeException(ex)}";
                inventory.TimedOut = inventory.TimedOut || IsTimeout(ex);
            }
        }

        private static void CollectSnmpInterfaces(IPEndPoint endpoint, OctetString community, int timeout, DeviceInventory inventory)
        {
            try
            {
#pragma warning disable 0618
                var table = Messenger.GetTable(VersionCode.V2, endpoint, community, OidIfTable, timeout, 20);
#pragma warning restore 0618

                var indexes = new List<int>();
                var descriptions = new Dictionary<int, string>();
                var names = new Dictionary<int, string>();
                var macs = new Dictionary<int, string>();
                var statuses = new Dictionary<int, string>();
                var inOctets = new Dictionary<int, long>();
                var outOctets = new Dictionary<int, long>();

                for (int row = 0; row < table.GetLength(0); row++)
                {
                    for (int col = 0; col < table.GetLength(1); col++)
                    {
                        var variable = table[row, col];
                        if (variable == null)
                        {
                            continue;
                        }

                        var parts = variable.Id.ToString().Split('.');
                        if (parts.Length < 2 || !int.TryParse(parts[parts.Length - 1], out int index))
                        {
                            continue;
                        }

                        if (!indexes.Contains(index))
                        {
                            indexes.Add(index);
                        }

                        var oid = variable.Id.ToString();
                        if (oid.EndsWith(".2." + index)) descriptions[index] = Decode(variable.Data);
                        else if (oid.EndsWith(".1." + index)) names[index] = Decode(variable.Data);
                        else if (oid.EndsWith(".6." + index)) macs[index] = FormatMac(Decode(variable.Data));
                        else if (oid.EndsWith(".8." + index)) statuses[index] = Decode(variable.Data);
                        else if (oid.EndsWith(".10." + index)) inOctets[index] = ToLong(variable.Data);
                        else if (oid.EndsWith(".16." + index)) outOctets[index] = ToLong(variable.Data);
                    }
                }

                foreach (var index in indexes.OrderBy(i => i))
                {
                    inventory.SnmpInterfaces.Add(new SnmpInterfaceInfo
                    {
                        Index = index,
                        Name = names.TryGetValue(index, out var name) ? name : index.ToString(),
                        Description = descriptions.TryGetValue(index, out var desc) ? desc : string.Empty,
                        MacAddress = macs.TryGetValue(index, out var mac) ? mac : string.Empty,
                        Status = statuses.TryGetValue(index, out var status) ? status : string.Empty,
                        InOctets = inOctets.TryGetValue(index, out var inO) ? inO : 0,
                        OutOctets = outOctets.TryGetValue(index, out var outO) ? outO : 0
                    });
                }
            }
            catch
            {
                // Interfaces are optional; don't fail the whole device.
            }
        }

        #endregion

        #region Helpers

        private static string Clean(object value)
        {
            if (value == null || value == DBNull.Value)
            {
                return null;
            }
            var text = value.ToString().Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        private static int ToInt(object value)
        {
            if (value == null || value == DBNull.Value)
            {
                return 0;
            }
            return Convert.ToInt32(value);
        }

        private static double ToDouble(object value)
        {
            if (value == null || value == DBNull.Value)
            {
                return 0;
            }
            return Convert.ToDouble(value);
        }

        private static string[] ToStringArray(object value)
        {
            if (value == null || value == DBNull.Value)
            {
                return Array.Empty<string>();
            }
            if (value is string[] array)
            {
                return array;
            }
            return new[] { value.ToString() };
        }

        private static string Decode(IDictionary<string, ISnmpData> map, string oid)
        {
            return map.TryGetValue(oid, out var data) ? Decode(data) : null;
        }

        private static string Decode(ISnmpData data)
        {
            if (data == null)
            {
                return null;
            }
            return data.ToString();
        }

        private static long ToLong(ISnmpData data)
        {
            if (data == null)
            {
                return 0;
            }
            var counter = data as Counter32;
            if (counter != null)
            {
                return counter.ToUInt32();
            }
            var counter64 = data as Counter64;
            if (counter64 != null)
            {
                return (long)counter64.ToUInt64();
            }
            var gauge = data as Gauge32;
            if (gauge != null)
            {
                return gauge.ToUInt32();
            }
            var integer = data as Integer32;
            if (integer != null)
            {
                return integer.ToInt32();
            }
            return long.TryParse(data.ToString(), out var result) ? result : 0;
        }

        private static string FormatMac(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return null;
            }

            // SharpSnmpLib renders OctetString as ASCII; hex MACs come through as control chars.
            var bytes = raw.Trim('\0').Select(c => (byte)c).ToArray();
            if (bytes.Length == 6)
            {
                return string.Join(":", bytes.Select(b => b.ToString("X2")));
            }
            return raw;
        }

        #endregion
    }

    public static class InventoryCache
    {
        private static readonly ConcurrentDictionary<string, DeviceInventory> Cache =
            new ConcurrentDictionary<string, DeviceInventory>(StringComparer.OrdinalIgnoreCase);

        public static DeviceInventory Get(string host)
        {
            if (host == null)
            {
                return null;
            }
            if (Cache.TryGetValue(host, out var device) &&
                device.CollectedUtc.HasValue &&
                (DateTime.UtcNow - device.CollectedUtc.Value).TotalMinutes < 5)
            {
                return device;
            }
            return null;
        }

        public static void Set(DeviceInventory device)
        {
            if (device?.Host != null)
            {
                Cache[device.Host] = device;
            }
        }
    }
}
