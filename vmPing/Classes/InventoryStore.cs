using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace vmPing.Classes
{
    public static class InventoryStore
    {
        public static string FilePath => Path.Combine(
            Path.GetDirectoryName(Configuration.FilePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "inventory.xml");

        public static void Save(List<DeviceInventory> devices)
        {
            try
            {
                var doc = new XDocument(
                    new XElement("inventory",
                        new XElement("generated", DateTime.UtcNow.ToString("o")),
                        new XElement("devices",
                            (devices ?? new List<DeviceInventory>()).Select(d => d.ToXml()))));
                doc.Save(FilePath);
            }
            catch
            {
                // Persistence is best-effort.
            }
        }

        public static void Merge(IEnumerable<DeviceInventory> devices)
        {
            if (devices == null)
            {
                return;
            }

            var merged = new Dictionary<string, DeviceInventory>(StringComparer.OrdinalIgnoreCase);
            foreach (var device in Load())
            {
                if (!string.IsNullOrWhiteSpace(device.Host))
                {
                    merged[device.Host] = device;
                }
            }

            foreach (var device in devices)
            {
                if (device != null && !string.IsNullOrWhiteSpace(device.Host))
                {
                    merged[device.Host] = device;
                }
            }

            Save(merged.Values
                .OrderBy(d => d.Host, StringComparer.OrdinalIgnoreCase)
                .ToList());
        }

        public static List<DeviceInventory> Load()
        {
            var devices = new List<DeviceInventory>();
            try
            {
                if (!File.Exists(FilePath))
                {
                    return devices;
                }
                var doc = XDocument.Load(FilePath);
                devices = doc.Root?.Element("devices")?
                    .Elements("device")
                    .Select(DeviceInventory.FromXml)
                    .ToList() ?? new List<DeviceInventory>();
            }
            catch
            {
                // Loading is best-effort.
            }
            return devices;
        }
    }
}