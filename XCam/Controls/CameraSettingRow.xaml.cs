using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using XCam.Models;

namespace XCam.Controls;

public partial class CameraSettingRow : UserControl
{
    internal CameraProperty Definition { get; }
    internal event Action<CameraSettingRow, object>? ApplyRequested;
    internal CameraSettingRow(CameraProperty property, JsonElement value, bool readOnly)
    {
        Definition = property; InitializeComponent();
        NameText.Text = property.Name;
        if (property.Help.Length > 0) { HelpText.Text = property.Help; HelpText.Visibility = Visibility.Visible; }
        System.Windows.Automation.AutomationProperties.SetName(BooleanInput, property.Name);
        System.Windows.Automation.AutomationProperties.SetName(ChoiceInput, property.Name);
        System.Windows.Automation.AutomationProperties.SetName(ValueInput, property.Name);
        System.Windows.Automation.AutomationProperties.SetName(ApplyButton, "Apply " + property.Name);
        if (!property.Writable)
        {
            ApplyButton.Visibility = Visibility.Collapsed; ReadOnlyValue.Visibility = Visibility.Visible;
            ReadOnlyValue.Text = property.Kind == CameraSettingKind.Choice && value.TryGetInt32Safe(out int number)
                ? property.Options?.FirstOrDefault(option => option.Value == number)?.Name ?? number.ToString()
                : value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        }
        else
        {
            switch (property.Kind)
            {
                case CameraSettingKind.Boolean:
                    BooleanInput.Visibility = Visibility.Visible; BooleanInput.IsChecked = value.ValueKind == JsonValueKind.True; break;
                case CameraSettingKind.Choice:
                    ChoiceInput.Visibility = Visibility.Visible; ChoiceInput.ItemsSource = property.Options;
                    ChoiceInput.SelectedValue = value.GetInt32(); break;
                default:
                    ValueInput.Visibility = Visibility.Visible;
                    ValueInput.Text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
                    ValueInput.ToolTip = property.Kind == CameraSettingKind.Number ? $"{property.Minimum}–{property.Maximum}, step {property.Step}" : "HH:mm:ss";
                    break;
            }
        }
        IsEnabled = !readOnly || !property.Writable;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        object value = Definition.Kind switch {
            CameraSettingKind.Boolean => BooleanInput.IsChecked == true,
            CameraSettingKind.Choice => ChoiceInput.SelectedValue ?? "",
            _ => ValueInput.Text.Trim()
        };
        ApplyRequested?.Invoke(this, value);
    }
}
