using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Net;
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
            Unreachable
        }

        public static async Task<InventoryCollectionResult> CollectAsync(
            IEnumerable<string> hosts,
            WmiCredentials credentials,
            IProgress<InventoryProgress> progress,
            CancellationToken cancellationToken)
        {
            var hostList = hosts.Distinct().Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
            var collection = new InventoryCollectionResult();

            if (hostList.Count == 0)
            {
                return collection;
            }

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
                if (preflight == WmiProbeResult.AccessDenied)
                {
                    collection.AuthenticationAborted = true;
                    collection.Message = "Las credenciales WMI fueron rechazadas. Se detuvo la recolección antes de contactar al resto de los equipos para evitar bloqueos de cuenta.";
                    return collection;
                }

                credentialsValidated = preflight == WmiProbeResult.Ok;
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

                        var device = await Task.Run(() => CollectHost(host, credentials), authCts.Token).ConfigureAwait(false);
                        results.Add(device);

                        // Si no se pudo validar previamente y un equipo rechaza la cuenta,
                        // detener el resto para no acumular inicios de sesión fallidos.
                        if (device.AccessDenied && !credentialsValidated)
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

        private static WmiProbeResult PreflightWmi(IList<string> hosts, WmiCredentials credentials)
        {
            // Probar hasta 3 equipos para distinguir "cuenta rechazada" de "equipo apagado".
            var attempts = Math.Min(3, hosts.Count);
            var anyAccessDenied = false;

            for (var i = 0; i < attempts; i++)
            {
                var probe = TryConnectWmi(hosts[i], credentials);
                if (probe == WmiProbeResult.Ok)
                {
                    return WmiProbeResult.Ok;
                }
                if (probe == WmiProbeResult.AccessDenied)
                {
                    anyAccessDenied = true;
                }
            }

            return anyAccessDenied ? WmiProbeResult.AccessDenied : WmiProbeResult.Unreachable;
        }

        private static WmiProbeResult TryConnectWmi(string host, WmiCredentials credentials)
        {
            try
            {
                var options = BuildConnectionOptions(credentials, host);
                var scope = new ManagementScope($@"\\{host}\root\cimv2", options);
                scope.Connect();
                return scope.IsConnected ? WmiProbeResult.Ok : WmiProbeResult.Unreachable;
            }
            catch (Exception ex)
            {
                return IsAccessDenied(ex) ? WmiProbeResult.AccessDenied : WmiProbeResult.Unreachable;
            }
        }

        private static DeviceInventory CollectHost(string host, WmiCredentials credentials)
        {
            var inventory = new DeviceInventory
            {
                Host = host,
                Source = "Sin datos",
                CollectedUtc = DateTime.UtcNow
            };

            var aliases = Alias.GetAll();
            if (host != null && aliases.ContainsKey(host.ToLower()))
            {
                inventory.Alias = aliases[host.ToLower()];
            }

            bool wmiOk = false;
            bool snmpOk = false;

            if (ApplicationOptions.InventoryWmiEnabled)
            {
                wmiOk = CollectWmi(host, credentials, inventory);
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
                inventory.ErrorMessage = inventory.AccessDenied
                    ? "Sin permisos WMI. La cuenta no puede iniciar sesión en el equipo."
                    : "No se pudo obtener información. Verifique que el equipo esté encendido y accesible, y que las credenciales o community SNMP sean correctas.";
            }

            return inventory;
        }

        #region WMI

        private static ConnectionOptions BuildConnectionOptions(WmiCredentials credentials, string host)
        {
            var options = new ConnectionOptions
            {
                Timeout = TimeSpan.FromSeconds(Math.Max(1, ApplicationOptions.InventoryTimeoutSeconds)),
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

        private static bool CollectWmi(string host, WmiCredentials credentials, DeviceInventory inventory)
        {
            try
            {
                var options = BuildConnectionOptions(credentials, host);

                var scope = new ManagementScope($@"\\{host}\root\cimv2", options);
                scope.Connect();
                if (!scope.IsConnected)
                {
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

                foreach (var query in queries)
                {
                    var values = QueryWmiFirst(scope, query.Value.Item1, query.Value.Item2);
                    if (values != null)
                    {
                        data[query.Key] = values;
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
                using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(WmiQueryMemory)))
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
                }

                // Disks.
                using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(WmiQueryDisk)))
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
                }

                // Network.
                using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(WmiQueryNet)))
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
                }

                return true;
            }
            catch (Exception ex)
            {
                inventory.AccessDenied = IsAccessDenied(ex);
                return false;
            }
        }

        private static Dictionary<string, object> QueryWmiFirst(ManagementScope scope, string query, string[] properties)
        {
            using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(query)))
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

            if (ex is ManagementException management)
            {
                var status = unchecked((uint)(int)management.ErrorCode);
                var hresult = unchecked((uint)management.HResult);
                if (status == 0x80070005u || status == 0x8007052Eu ||
                    hresult == 0x80070005u || hresult == 0x8007052Eu)
                {
                    return true;
                }
            }

            if (ex is System.Runtime.InteropServices.COMException com)
            {
                var code = unchecked((uint)com.HResult);
                if (code == 0x80070005u || code == 0x8007052Eu)
                {
                    return true;
                }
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
                "credentials", "credenciales", "not authorized", "no autorizado"
            };

            if (authMarkers.Any(marker => message.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            return ex.InnerException != null && IsAccessDenied(ex.InnerException);
        }

        #endregion

        #region SNMP

        private static bool CollectSnmp(string host, DeviceInventory inventory)
        {
            try
            {
                var endpoint = new IPEndPoint(IPAddress.Parse(host), ApplicationOptions.InventorySnmpPort);
                var community = new OctetString(ApplicationOptions.InventorySnmpCommunity ?? "public");
                var timeout = ApplicationOptions.InventoryTimeoutSeconds * 1000;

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
            catch
            {
                return false;
            }
        }

        private static void CollectSnmpInterfaces(IPEndPoint endpoint, OctetString community, int timeout, DeviceInventory inventory)
        {
            try
            {
                var table = Messenger.GetTable(VersionCode.V2, endpoint, community, OidIfTable, timeout, 20);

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
                        else if (oid.EndsWith(".1." + index)) names[index] = index.ToString();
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
