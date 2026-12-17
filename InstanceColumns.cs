using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CodexMulti;

public partial class MainWindow
{
    private static readonly (string Id, string Label, int Width)[] Metrics =
    [
        ("live", "实时 tok/s", 92),
        ("speed", "今日均速", 94),
        ("ttft", "首字耗时", 100),
        ("output", "今日输出", 104),
        ("quota", "剩余额度", 168)
    ];

    private void InitializeColumns()
    {
        store.Data.HiddenMetrics ??= ["speed", "output"];
        ColumnHeader.ContextMenu.Closed += (_, _) =>
        {
            ColumnHeader.ContextMenu.ClearValue(ContextMenu.PlacementTargetProperty);
            ColumnHeader.ContextMenu.ClearValue(ContextMenu.PlacementProperty);
        };
        foreach (var (id, label, _) in Metrics)
        {
            var item = new MenuItem
            {
                Header = label, Tag = id, IsCheckable = true, StaysOpenOnClick = true,
                IsChecked = !store.Data.HiddenMetrics.Contains(id)
            };
            item.Checked += ColumnChanged;
            item.Unchecked += ColumnChanged;
            ColumnHeader.ContextMenu.Items.Add(item);
        }
        ApplyColumns();
    }

    private void ApplyColumns()
    {
        double minimum = 704;
        foreach (var (id, _, width) in Metrics)
        {
            var visible = !store.Data.HiddenMetrics.Contains(id);
            Resources[id + "Width"] = new GridLength(visible ? width : 0);
            Resources[id + "Visibility"] = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible) minimum += width;
        }
        ColumnTable.MinWidth = minimum;
        if (sortMetric != null && store.Data.HiddenMetrics.Contains(sortMetric))
        {
            sortMetric = null;
            ApplySort();
        }
    }

    private void ColumnChanged(object sender, RoutedEventArgs e)
    {
        var item = (MenuItem)sender;
        var id = (string)item.Tag;
        if (item.IsChecked) store.Data.HiddenMetrics.Remove(id);
        else store.Data.HiddenMetrics.Add(id);
        ApplyColumns();
        try { store.Save(); }
        catch (Exception ex) { Footer.Text = "保存列设置失败 " + Secrets.Redact(ex.Message); }
    }

    private void ShowColumns(object sender, RoutedEventArgs e)
    {
        var menu = ColumnHeader.ContextMenu;
        menu.PlacementTarget = (Button)sender;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
