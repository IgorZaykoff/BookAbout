// Предоставляет присоединяемые свойства WPF для оформления рабочей области. Статические методы чтения
// и записи образуют контракт с XAML.

using System.Windows;

namespace BookForm;

public static class WorkspaceChrome
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached("Icon", typeof(string), typeof(WorkspaceChrome), new PropertyMetadata(""));
    public static string GetIcon(DependencyObject element) => (string)element.GetValue(IconProperty);
    public static void SetIcon(DependencyObject element, string value) => element.SetValue(IconProperty, value);

    public static readonly DependencyProperty SelectedProperty = DependencyProperty.RegisterAttached("Selected", typeof(bool), typeof(WorkspaceChrome), new PropertyMetadata(false));
    public static bool GetSelected(DependencyObject element) => (bool)element.GetValue(SelectedProperty);
    public static void SetSelected(DependencyObject element, bool value) => element.SetValue(SelectedProperty, value);
}
