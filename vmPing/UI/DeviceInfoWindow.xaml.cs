using System;
using System.Linq;
using System.Windows;
using vmPing.Classes;

namespace vmPing.UI
{
    public partial class DeviceInfoWindow : Window
    {
        public DeviceInfoWindow(DeviceInventory device)
        {
            InitializeComponent();
            Topmost = ApplicationOptions.IsAlwaysOnTopEnabled;

            var displayName = !string.IsNullOrEmpty(device.Alias)
                ? $"{device.Alias} ({device.Host})"
                : device.Host;
            Title = $"Detalle de Equipo - {displayName}";
            lblTitle.Text = displayName;
            lblHost.Text = $"Recolectado: {device.CollectedLocalText} | Fuente: {device.Source} | {device.IsReachableText}";

            if (!device.IsReachable && device.ErrorMessage != null)
            {
                lblHost.Text += $" | {device.ErrorMessage}";
            }

            lblSource.Text = device.Source ?? "Sin datos";

            // WMI (PCs).
            txtWmiManufacturer.Text = Value(device.Manufacturer);
            txtWmiModel.Text = Value(device.Model);
            txtWmiSerial.Text = Value(device.SerialNumber);
            txtWmiUuid.Text = Value(device.Uuid);
            txtWmiOs.Text = Value(device.OsCaption);
            txtWmiOsVersion.Text = Value(
                string.Join(" / ", new[] { device.OsVersion, device.OsBuildNumber }
                    .Where(v => !string.IsNullOrWhiteSpace(v))));
            txtWmiArch.Text = Value(device.OsArchitecture);
            txtWmiDomain.Text = Value(device.Domain);
            txtWmiDnsName.Text = Value(device.DnsHostname);
            txtWmiSystemType.Text = Value(device.SystemType);
            txtWmiCpu.Text = Value(device.CpuName);
            txtWmiCpuCounts.Text = device.CpuCores > 0 || device.CpuLogicalProcessors > 0
                ? $"{device.CpuCores} / {device.CpuLogicalProcessors}"
                : "-";
            txtWmiRam.Text = device.TotalRamGB > 0
                ? $"{device.TotalRamGB:0.#} GB / {device.RamSlots} ranura(s)"
                : "-";
            txtWmiIp.Text = Value(device.Ipv4);
            txtWmiMac.Text = Value(device.MacAddresses);
            txtWmiDhcp.Text = Value(device.DhcpEnabled);
            txtWmiBoot.Text = Value(device.LastBootUpTime);
            txtWmiDisks.Text = device.Disks != null && device.Disks.Count > 0
                ? string.Join("; ", device.Disks.Select(d => $"{d.Label}: {d.SizeGB:0.#} GB ({d.FreeGB:0.#} GB libres)"))
                : "-";

            // SNMP.
            txtSysName.Text = string.IsNullOrEmpty(device.SnmpSysName) ? "-" : device.SnmpSysName;
            txtSysDescr.Text = string.IsNullOrEmpty(device.SnmpSysDescr) ? "-" : device.SnmpSysDescr;
            txtLocation.Text = string.IsNullOrEmpty(device.SnmpLocation) ? "-" : device.SnmpLocation;
            txtContact.Text = string.IsNullOrEmpty(device.SnmpContact) ? "-" : device.SnmpContact;
            txtUptime.Text = string.IsNullOrEmpty(device.SnmpUptime) ? "-" : device.SnmpUptime;
        }

        private static string Value(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "-" : value;
        }
    }
}
