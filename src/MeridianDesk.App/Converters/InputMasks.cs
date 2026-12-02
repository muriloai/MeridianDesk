using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MeridianDesk.App.Converters;

public enum InputMaskKind
{
    None = 0,
    Date = 1,
    Birthday = 2,
    Time = 3,
    Phone = 4
}

public static class MaskAssist
{
    private static readonly DependencyProperty IsUpdatingProperty =
        DependencyProperty.RegisterAttached(
            "IsUpdating",
            typeof(bool),
            typeof(MaskAssist),
            new PropertyMetadata(false));

    public static readonly DependencyProperty MaskProperty =
        DependencyProperty.RegisterAttached(
            "Mask",
            typeof(InputMaskKind),
            typeof(MaskAssist),
            new PropertyMetadata(InputMaskKind.None, OnMaskChanged));

    public static readonly DependencyProperty PhoneTypeProperty =
        DependencyProperty.RegisterAttached(
            "PhoneType",
            typeof(string),
            typeof(MaskAssist),
            new PropertyMetadata("Celular", OnPhoneTypeChanged));

    public static InputMaskKind GetMask(DependencyObject obj) => (InputMaskKind)obj.GetValue(MaskProperty);
    public static void SetMask(DependencyObject obj, InputMaskKind value) => obj.SetValue(MaskProperty, value);

    public static string GetPhoneType(DependencyObject obj) => (string)obj.GetValue(PhoneTypeProperty);
    public static void SetPhoneType(DependencyObject obj, string value) => obj.SetValue(PhoneTypeProperty, value);

    private static bool GetIsUpdating(DependencyObject obj) => (bool)obj.GetValue(IsUpdatingProperty);
    private static void SetIsUpdating(DependencyObject obj, bool value) => obj.SetValue(IsUpdatingProperty, value);

    private static void OnMaskChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not System.Windows.Controls.TextBox tb) return;

        tb.TextChanged -= OnTextChanged;
        tb.PreviewTextInput -= OnPreviewTextInput;
        DataObject.RemovePastingHandler(tb, OnPasting);

        if ((InputMaskKind)e.NewValue != InputMaskKind.None)
        {
            tb.TextChanged += OnTextChanged;
            tb.PreviewTextInput += OnPreviewTextInput;
            DataObject.AddPastingHandler(tb, OnPasting);
        }
    }

    private static void OnPhoneTypeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is System.Windows.Controls.TextBox tb && GetMask(tb) == InputMaskKind.Phone)
        {
            ApplyMask(tb);
        }
    }

    private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox tb) return;
        var mask = GetMask(tb);
        if (mask is InputMaskKind.Date or InputMaskKind.Birthday or InputMaskKind.Time)
        {
            if (e.Text.Any(ch => !char.IsDigit(ch)))
            {
                e.Handled = true;
            }
        }
        else if (mask == InputMaskKind.Phone)
        {
            var phoneType = GetPhoneType(tb);
            if (string.Equals(phoneType, "Celular", StringComparison.OrdinalIgnoreCase))
            {
                if (e.Text.Any(ch => !char.IsDigit(ch) && ch != '+'))
                {
                    e.Handled = true;
                }
            }
        }
    }

    private static void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox tb) return;
        if (!e.SourceDataObject.GetDataPresent(DataFormats.Text)) return;

        tb.Dispatcher.BeginInvoke(() => ApplyMask(tb));
    }

    private static void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb && !GetIsUpdating(tb))
        {
            ApplyMask(tb);
        }
    }

    private static void ApplyMask(System.Windows.Controls.TextBox tb)
    {
        if (GetIsUpdating(tb)) return;

        var mask = GetMask(tb);
        var original = tb.Text ?? string.Empty;
        var phoneType = GetPhoneType(tb);

        var formatted = mask switch
        {
            InputMaskKind.Date => FormatSlashDate(original, maxDigits: 8),
            InputMaskKind.Birthday => FormatSlashDate(original, maxDigits: 8),
            InputMaskKind.Time => FormatTime(original),
            InputMaskKind.Phone => FormatPhone(original, phoneType),
            _ => original
        };

        if (string.Equals(formatted, original, StringComparison.Ordinal))
        {
            return;
        }

        SetIsUpdating(tb, true);
        try
        {
            var caretFromEnd = Math.Max(0, original.Length - tb.CaretIndex);
            tb.Text = formatted;
            var newCaret = Math.Max(0, formatted.Length - caretFromEnd);
            tb.CaretIndex = Math.Clamp(newCaret, 0, formatted.Length);
        }
        finally
        {
            SetIsUpdating(tb, false);
        }
    }

    private static string FormatSlashDate(string input, int maxDigits)
    {
        var digits = ExtractDigits(input, maxDigits);
        if (digits.Length == 0) return string.Empty;
        if (digits.Length <= 2) return digits;
        if (digits.Length <= 4) return $"{digits[..2]}/{digits[2..]}";
        return $"{digits[..2]}/{digits.Substring(2, 2)}/{digits[4..]}";
    }

    private static string FormatTime(string input)
    {
        var digits = ExtractDigits(input, 4);
        if (digits.Length == 0) return string.Empty;
        if (digits.Length <= 2) return digits;
        return $"{digits[..2]}:{digits[2..]}";
    }

    private static string FormatPhone(string input, string? phoneType)
    {
        var trimmed = input.Trim();
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;

        var isMobile = string.Equals(phoneType, "Celular", StringComparison.OrdinalIgnoreCase);
        var isLandline = string.Equals(phoneType, "Fixo", StringComparison.OrdinalIgnoreCase);

        if (!isMobile && !isLandline)
        {
            return input;
        }

        var hasPlus = trimmed.StartsWith('+');
        if (isLandline)
        {
            if (hasPlus || trimmed.StartsWith("0800", StringComparison.Ordinal) || trimmed.StartsWith("0300", StringComparison.Ordinal))
            {
                return input;
            }

            var d = ExtractDigits(trimmed, 10);
            if (d.Length <= 2) return d;
            if (d.Length <= 6) return $"({d[..2]}) {d[2..]}";
            return $"({d[..2]}) {d.Substring(2, 4)}-{d[6..]}";
        }

        // Celular mask: supports +55 or local 11-digit BR format
        if (hasPlus)
        {
            var d = ExtractDigits(trimmed, 15);
            if (d.Length == 0) return "+";
            if (d.StartsWith("55", StringComparison.Ordinal) && d.Length > 2)
            {
                var local = d[2..];
                if (local.Length > 11) local = local[..11];
                if (local.Length <= 2) return $"+55 ({local}";
                if (local.Length <= 7) return $"+55 ({local[..2]}) {local[2..]}";
                return $"+55 ({local[..2]}) {local.Substring(2, 5)}-{local[7..]}";
            }
            return $"+{d}";
        }

        var digits = ExtractDigits(trimmed, 11);
        if (digits.Length == 0) return string.Empty;
        if (digits.Length <= 2) return $"({digits}";
        if (digits.Length <= 6) return $"({digits[..2]}) {digits[2..]}";
        if (digits.Length <= 10) return $"({digits[..2]}) {digits.Substring(2, 4)}-{digits[6..]}";
        return $"({digits[..2]}) {digits.Substring(2, 5)}-{digits[7..]}";
    }

    private static string ExtractDigits(string input, int maxLen)
    {
        var sb = new StringBuilder(Math.Min(input.Length, maxLen));
        foreach (var ch in input)
        {
            if (char.IsDigit(ch))
            {
                sb.Append(ch);
                if (sb.Length >= maxLen) break;
            }
        }
        return sb.ToString();
    }
}
