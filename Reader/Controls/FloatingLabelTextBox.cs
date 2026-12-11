// Согласует положение подписи с текстом и клавиатурным фокусом. Изменение значения извне обновляет то
// же состояние, что и ручной ввод.

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Mello.Controls;

public class FloatingLabelTextBox : TextBox
{
    private static readonly DependencyPropertyKey IsLabelFloatedPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsLabelFloated),
            typeof(bool),
            typeof(FloatingLabelTextBox),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty IsLabelFloatedProperty =
        IsLabelFloatedPropertyKey.DependencyProperty;

    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(
            nameof(Label),
            typeof(string),
            typeof(FloatingLabelTextBox),
            new FrameworkPropertyMetadata(string.Empty));

    public static readonly DependencyProperty LabelBrushProperty =
        DependencyProperty.Register(
            nameof(LabelBrush),
            typeof(Brush),
            typeof(FloatingLabelTextBox),
            new FrameworkPropertyMetadata(Brushes.Gray));

    public static readonly DependencyProperty ActiveLabelBrushProperty =
        DependencyProperty.Register(
            nameof(ActiveLabelBrush),
            typeof(Brush),
            typeof(FloatingLabelTextBox),
            new FrameworkPropertyMetadata(Brushes.DarkOrange));

    public static readonly DependencyProperty LabelPlacementProperty =
        DependencyProperty.Register(
            nameof(LabelPlacement),
            typeof(FloatingLabelPlacement),
            typeof(FloatingLabelTextBox),
            new FrameworkPropertyMetadata(
                FloatingLabelPlacement.FloatTop,
                FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    static FloatingLabelTextBox()
    {
        DefaultStyleKeyProperty.OverrideMetadata(
            typeof(FloatingLabelTextBox),
            new FrameworkPropertyMetadata(typeof(FloatingLabelTextBox)));
    }

    [Category("Mello")]
    [Description("Placeholder text that becomes the field label.")]
    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    [Category("Mello")]
    [Description("Color of the inactive floating label.")]
    public Brush LabelBrush
    {
        get => (Brush)GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    [Category("Mello")]
    [Description("Color of the focused or populated floating label.")]
    public Brush ActiveLabelBrush
    {
        get => (Brush)GetValue(ActiveLabelBrushProperty);
        set => SetValue(ActiveLabelBrushProperty, value);
    }

    public bool IsLabelFloated => (bool)GetValue(IsLabelFloatedProperty);

    [Category("Mello")]
    [Description("FloatTop moves and scales the label; Left keeps a full-size label to the left of the editor.")]
    [DefaultValue(FloatingLabelPlacement.FloatTop)]
    public FloatingLabelPlacement LabelPlacement
    {
        get => (FloatingLabelPlacement)GetValue(LabelPlacementProperty);
        set => SetValue(LabelPlacementProperty, value);
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        UpdateLabelState();
    }

    protected override void OnGotKeyboardFocus(System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        UpdateLabelState();
    }

    protected override void OnLostKeyboardFocus(System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        UpdateLabelState();
    }

    private void UpdateLabelState()
        => SetValue(
            IsLabelFloatedPropertyKey,
            IsKeyboardFocusWithin || !string.IsNullOrWhiteSpace(Text));
}
