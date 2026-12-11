using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Mello.Controls;

public class FloatingLabelComboBox : ComboBox
{
    private static readonly DependencyPropertyKey IsLabelFloatedPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsLabelFloated),
            typeof(bool),
            typeof(FloatingLabelComboBox),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty IsLabelFloatedProperty =
        IsLabelFloatedPropertyKey.DependencyProperty;

    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(
            nameof(Label),
            typeof(string),
            typeof(FloatingLabelComboBox),
            new FrameworkPropertyMetadata(string.Empty));

    public static readonly DependencyProperty LabelBrushProperty =
        DependencyProperty.Register(
            nameof(LabelBrush),
            typeof(Brush),
            typeof(FloatingLabelComboBox),
            new FrameworkPropertyMetadata(Brushes.Gray));

    public static readonly DependencyProperty ActiveLabelBrushProperty =
        DependencyProperty.Register(
            nameof(ActiveLabelBrush),
            typeof(Brush),
            typeof(FloatingLabelComboBox),
            new FrameworkPropertyMetadata(Brushes.DarkOrange));

    public static readonly DependencyProperty LabelPlacementProperty =
        DependencyProperty.Register(
            nameof(LabelPlacement),
            typeof(FloatingLabelPlacement),
            typeof(FloatingLabelComboBox),
            new FrameworkPropertyMetadata(
                FloatingLabelPlacement.FloatTop,
                FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    private TextBox? _editableTextBox;

    static FloatingLabelComboBox()
    {
        DefaultStyleKeyProperty.OverrideMetadata(
            typeof(FloatingLabelComboBox),
            new FrameworkPropertyMetadata(typeof(FloatingLabelComboBox)));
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

    public override void OnApplyTemplate()
    {
        if (_editableTextBox is not null)
        {
            _editableTextBox.TextChanged -= EditableTextBox_TextChanged;
        }

        base.OnApplyTemplate();
        _editableTextBox = GetTemplateChild("PART_EditableTextBox") as TextBox;
        if (_editableTextBox is not null)
        {
            _editableTextBox.TextChanged += EditableTextBox_TextChanged;
        }

        UpdateLabelState();
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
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

    private void EditableTextBox_TextChanged(object sender, TextChangedEventArgs e)
        => UpdateLabelState();

    private void UpdateLabelState()
        => SetValue(
            IsLabelFloatedPropertyKey,
            IsKeyboardFocusWithin || SelectedItem is not null || !string.IsNullOrWhiteSpace(Text));
}
