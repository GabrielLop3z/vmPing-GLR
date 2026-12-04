using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using vmPing.Classes;

namespace vmPing.UI
{
    public partial class InventoryTargetsWindow : Window
    {
        private readonly ObservableCollection<InventoryTargetItem> _items =
            new ObservableCollection<InventoryTargetItem>();

        public List<string> SelectedHosts { get; private set; } = new List<string>();

        public InventoryTargetsWindow(IEnumerable<string> hosts, IEnumerable<string> preselected)
        {
            InitializeComponent();

            var previous = new HashSet<string>(
                preselected ?? Enumerable.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            var aliases = Alias.GetAll();

            foreach (var host in (hosts ?? Enumerable.Empty<string>())
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(h => h, StringComparer.OrdinalIgnoreCase))
            {
                string alias = null;
                if (aliases != null && aliases.TryGetValue(host.ToLower(), out var found))
                {
                    alias = found;
                }

                var item = new InventoryTargetItem
                {
                    Host = host,
                    Display = string.IsNullOrWhiteSpace(alias) ? host : $"{host}  -  {alias}",
                    IsSelected = previous.Contains(host)
                };
                item.PropertyChanged += Item_PropertyChanged;
                _items.Add(item);
            }

            TargetsList.ItemsSource = _items;
            UpdateCount();
        }

        private void Item_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(InventoryTargetItem.IsSelected))
            {
                UpdateCount();
            }
        }

        private void UpdateCount()
        {
            var count = _items.Count(i => i.IsSelected);
            lblCount.Text = count == 1 ? "1 equipo seleccionado" : $"{count} equipos seleccionados";
            lblError.Visibility = Visibility.Collapsed;
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _items)
            {
                item.IsSelected = true;
            }
        }

        private void SelectNone_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in _items)
            {
                item.IsSelected = false;
            }
        }

        private void Continue_Click(object sender, RoutedEventArgs e)
        {
            SelectedHosts = _items.Where(i => i.IsSelected).Select(i => i.Host).ToList();

            if (SelectedHosts.Count == 0)
            {
                lblError.Text = "Seleccione al menos un PC para continuar.";
                lblError.Visibility = Visibility.Visible;
                return;
            }

            DialogResult = true;
        }
    }

    public sealed class InventoryTargetItem : INotifyPropertyChanged
    {
        private bool _isSelected;

        public string Host { get; set; }
        public string Display { get; set; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }
}
