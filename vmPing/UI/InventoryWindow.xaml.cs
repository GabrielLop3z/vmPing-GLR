using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using ClosedXML.Excel;
using Microsoft.Win32;
using vmPing.Classes;

namespace vmPing.UI
{
    public partial class InventoryWindow : Window
    {
        private readonly List<string> _allHosts;
        private List<string> _selectedHosts;
        private List<DeviceInventory> _devices = new List<DeviceInventory>();
        private CancellationTokenSource _cancellation;
        private bool _isCollecting;

        public InventoryWindow(List<string> hosts)
        {
            InitializeComponent();
            Topmost = ApplicationOptions.IsAlwaysOnTopEnabled;
            UpdateCredentialButton();
            Closed += (sender, e) => _cancellation?.Cancel();

            _allHosts = hosts ?? new List<string>();

            // En la primera recolección no se preselecciona nada: el usuario debe marcar
            // solo los PCs para no contactar por error servidores POS.
            _selectedHosts = new List<string>();
            lblSubtitle.Text = ApplicationOptions.InventoryWmiEnabled
                ? $"{_allHosts.Count} equipo(s) disponibles. Fuente: WMI (PCs) con respaldo SNMP. Recolección manual."
                : $"{_allHosts.Count} equipo(s) disponibles. Fuente: SNMP. Recolección manual.";
            btnExportExcel.IsEnabled = false;
            btnExportHtml.IsEnabled = false;

            if (_allHosts.Count == 0)
            {
                lblStatus.Text = "No hay equipos activos para inventariar.";
                btnRefresh.IsEnabled = false;
                return;
            }

            lblStatus.Text = ApplicationOptions.InventoryWmiEnabled
                ? "Seleccione los PCs y presione Recolectar ahora. Las credenciales WMI solo se guardan en memoria."
                : "Presione Recolectar ahora para consultar por SNMP. No se realiza ninguna conexión automática.";
        }

        private bool EnsureCredentials()
        {
            if (InventoryCredentialStore.HasCredentials)
            {
                return true;
            }

            var dialog = new InventoryCredentialWindow { Owner = this };
            if (dialog.ShowDialog() != true)
            {
                return false;
            }

            InventoryCredentialStore.Set(dialog.Credentials);
            return true;
        }

        private void UpdateCredentialButton()
        {
            btnForgetCredentials.IsEnabled = InventoryCredentialStore.HasCredentials && !_isCollecting;
        }

        private async System.Threading.Tasks.Task CollectAsync()
        {
            if (ApplicationOptions.InventoryWmiEnabled)
            {
                var targets = new InventoryTargetsWindow(_allHosts, _selectedHosts) { Owner = this };
                if (targets.ShowDialog() != true)
                {
                    return;
                }

                _selectedHosts = targets.SelectedHosts;

                if (!EnsureCredentials())
                {
                    return;
                }
            }
            else
            {
                _selectedHosts = new List<string>(_allHosts);
            }

            _isCollecting = true;
            UpdateCredentialButton();
            btnRefresh.IsEnabled = false;
            btnCancel.Visibility = Visibility.Visible;
            btnExportExcel.IsEnabled = false;
            btnExportHtml.IsEnabled = false;
            progressBar.Value = 0;
            lblProgress.Text = $"0 / {_selectedHosts.Count}";

            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();

            var progress = new Progress<InventoryProgress>(p =>
            {
                if (p.Total > 0)
                {
                    progressBar.Value = (double)p.Completed / p.Total * 100;
                    lblProgress.Text = $"{p.Completed} / {p.Total}";
                }
                lblStatus.Text = string.IsNullOrEmpty(p.CurrentHost)
                    ? p.Message
                    : $"{p.CurrentHost} - {p.Message}";
            });

            try
            {
                InventoryCollectionResult result;
                try
                {
                    result = await InventoryService.CollectAsync(
                        _selectedHosts,
                        InventoryCredentialStore.Current,
                        progress,
                        _cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    lblStatus.Text = "Recolección cancelada.";
                    return;
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error al recolectar el inventario: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (_cancellation.IsCancellationRequested)
                {
                    _devices = result.Devices ?? new List<DeviceInventory>();
                    dgInventory.ItemsSource = _devices;
                    btnExportExcel.IsEnabled = _devices.Count > 0;
                    btnExportHtml.IsEnabled = _devices.Count > 0;
                    lblStatus.Text = "Recolección cancelada.";
                    return;
                }

                _devices = result.Devices ?? new List<DeviceInventory>();

                btnExportExcel.IsEnabled = _devices.Count > 0;
                btnExportHtml.IsEnabled = _devices.Count > 0;
                progressBar.Value = 100;
                lblProgress.Text = $"{_devices.Count} / {_selectedHosts.Count}";

                var errorCount = _devices.Count(d =>
                    !string.IsNullOrWhiteSpace(d.ErrorCode) || !string.IsNullOrWhiteSpace(d.ErrorMessage));
                lblSubtitle.Text = $"{_selectedHosts.Count} PC(s) seleccionados. Disponible: {_devices.Count(d => d.IsReachable)} - Sin datos: {_devices.Count(d => !d.IsReachable)} - Con error: {errorCount}";

                dgInventory.ItemsSource = _devices;

                if (!result.AuthenticationAborted && _devices.Count > 0)
                {
                    InventoryStore.Merge(_devices);
                }

                if (result.AuthenticationAborted)
                {
                    InventoryCredentialStore.Clear();
                    MessageBox.Show(result.Message, "Credenciales WMI rechazadas", MessageBoxButton.OK, MessageBoxImage.Warning);
                    lblStatus.Text = result.Message;
                }
                else if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    lblStatus.Text = result.Message;
                }
                else
                {
                    lblStatus.Text = "Recolección finalizada. Las credenciales permanecen en memoria hasta cerrar vmPing o presionar 'Olvidar credenciales'.";
                }
            }
            finally
            {
                _isCollecting = false;
                btnRefresh.IsEnabled = true;
                btnCancel.Visibility = Visibility.Collapsed;
                UpdateCredentialButton();
            }
        }

        private void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_isCollecting)
            {
                return;
            }
            _ = CollectAsync();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            _cancellation?.Cancel();
            lblStatus.Text = "Cancelando recolección...";
        }

        private void BtnForgetCredentials_Click(object sender, RoutedEventArgs e)
        {
            if (_isCollecting)
            {
                return;
            }
            InventoryCredentialStore.Clear();
            UpdateCredentialButton();
            lblStatus.Text = "Credenciales WMI olvidadas. Se solicitarán nuevamente la próxima vez.";
            MessageBox.Show(this, "Se eliminaron las credenciales WMI de la memoria. La próxima recolección las solicitará de nuevo.", "Credenciales olvidadas", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void DgInventory_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (dgInventory.SelectedItem is DeviceInventory device)
            {
                OpenDetail(device);
            }
        }

        private void OpenDetail(DeviceInventory device)
        {
            var window = new DeviceInfoWindow(device)
            {
                Owner = this
            };
            window.ShowDialog();
        }

        private void BtnExportExcel_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Title = "Guardar inventario de Excel",
                Filter = "Archivo Excel (*.xlsx)|*.xlsx",
                DefaultExt = "xlsx",
                FileName = $"Inventario_{DateTime.Now:yyyyMMdd_HHmmss}"
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                using (var wb = new XLWorkbook())
                {
                    var ws = wb.Worksheets.Add("Inventario");

                    string[] headers =
                    {
                        "Host", "Alias", "Fuente", "Estado", "Codigo error", "Mensaje error",
                        "Fabricante", "Modelo", "Serial", "SO", "CPU", "Nucleos", "RAM (GB)", "IP", "MAC",
                        "sysName", "sysDescr", "Ubicacion", "Contacto", "Uptime", "Recolectado (UTC)"
                    };
                    for (int c = 0; c < headers.Length; c++)
                        ws.Cell(1, c + 1).Value = headers[c];

                    for (int r = 0; r < _devices.Count; r++)
                    {
                        var d = _devices[r];
                        int c = 1;
                        ws.Cell(r + 2, c++).Value = d.Host;
                        ws.Cell(r + 2, c++).Value = d.Alias ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.Source ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.IsReachableText;
                        ws.Cell(r + 2, c++).Value = d.ErrorCode ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.ErrorMessage ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.Manufacturer ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.Model ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.SerialNumber ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.OsCaption ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.CpuName ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.CpuCores;
                        ws.Cell(r + 2, c++).Value = d.TotalRamGB;
                        ws.Cell(r + 2, c++).Value = d.Ipv4 ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.MacAddresses ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.SnmpSysName ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.SnmpSysDescr ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.SnmpLocation ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.SnmpContact ?? string.Empty;
                        ws.Cell(r + 2, c++).Value = d.SnmpUptime ?? string.Empty;
                        ws.Cell(r + 2, c).Value = d.CollectedUtc?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty;
                    }

                    ws.Columns().AdjustToContents();
                    wb.SaveAs(dlg.FileName);
                    lblStatus.Text = $"Exportado a Excel: {Path.GetFileName(dlg.FileName)}";
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error al exportar a Excel: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnExportHtml_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Title = "Guardar inventario HTML",
                Filter = "Archivo HTML (*.html)|*.html",
                DefaultExt = "html",
                FileName = $"Inventario_{DateTime.Now:yyyyMMdd_HHmmss}"
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("<!DOCTYPE html><html><head><meta charset='utf-8'>");
                sb.AppendLine("<title>Inventario de Equipos - vmPing GLR</title>");
                sb.AppendLine("<style>body{font-family:Segoe UI,Arial,sans-serif;margin:24px;color:#1f2937}h1{font-size:22px}table{border-collapse:collapse;width:100%;font-size:12px}th,td{border:1px solid #d1d5db;padding:6px 8px;text-align:left}th{background:#f3f4f6;position:sticky;top:0}tr:nth-child(even){background:#f9fafb}.ok{color:#047857;font-weight:bold}.nook{color:#b91c1c}</style></head><body>");
                sb.AppendLine($"<h1>Inventario de Equipos</h1><p>Generado: {DateTime.Now:yyyy-MM-dd HH:mm:ss} - Total: {_devices.Count}</p>");
                sb.AppendLine("<table><thead><tr><th>Host</th><th>Alias</th><th>Fuente</th><th>Estado</th><th>Codigo error</th><th>Mensaje error</th><th>Fabricante</th><th>Modelo</th><th>Serial</th><th>SO</th><th>CPU</th><th>Nucleos</th><th>RAM (GB)</th><th>IP</th><th>MAC</th><th>sysName</th><th>sysDescr</th><th>Ubicacion</th><th>Contacto</th><th>Uptime</th></tr></thead><tbody>");

                foreach (var d in _devices)
                {
                    var state = d.IsReachable ? "<span class='ok'>Disponible</span>" : "<span class='nook'>Sin datos</span>";
                    sb.AppendLine($"<tr><td>{Encode(d.Host)}</td><td>{Encode(d.Alias)}</td><td>{Encode(d.Source)}</td><td>{state}</td><td>{Encode(d.ErrorCode)}</td><td>{Encode(d.ErrorMessage)}</td><td>{Encode(d.Manufacturer)}</td><td>{Encode(d.Model)}</td><td>{Encode(d.SerialNumber)}</td><td>{Encode(d.OsCaption)}</td><td>{Encode(d.CpuName)}</td><td>{d.CpuCores}</td><td>{d.TotalRamGB}</td><td>{Encode(d.Ipv4)}</td><td>{Encode(d.MacAddresses)}</td><td>{Encode(d.SnmpSysName)}</td><td>{Encode(d.SnmpSysDescr)}</td><td>{Encode(d.SnmpLocation)}</td><td>{Encode(d.SnmpContact)}</td><td>{Encode(d.SnmpUptime)}</td></tr>");
                }

                sb.AppendLine("</tbody></table></body></html>");
                File.WriteAllText(dlg.FileName, sb.ToString());
                lblStatus.Text = $"Exportado a HTML: {Path.GetFileName(dlg.FileName)}";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error al exportar a HTML: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static string Encode(string value)
        {
            return System.Net.WebUtility.HtmlEncode(value ?? string.Empty);
        }
    }
}
