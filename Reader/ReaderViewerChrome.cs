// Настраивает элементы встроенного просмотрщика WPF. Собственные команды ридера управляют навигацией
// по документу.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RetellsMello.Fb2Reader.OnePage;

public static class ReaderViewerChrome
{
    public static void RemoveBuiltInNavigation(FlowDocumentPageViewer viewer)
    {
        void Remove(object? sender, RoutedEventArgs e)
        {
            viewer.ApplyTemplate();
            if (FindDescendant<DockPanel>(viewer) is not { } dockPanel) return;

            foreach (var child in dockPanel.Children.OfType<UIElement>())
            {
                if (child is Grid grid && FindDescendant<Slider>(grid) is not null)
                {
                    grid.Visibility = Visibility.Collapsed;
                    break;
                }
            }
        }

        if (viewer.IsLoaded) Remove(viewer, new RoutedEventArgs());
        viewer.Loaded += Remove;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
