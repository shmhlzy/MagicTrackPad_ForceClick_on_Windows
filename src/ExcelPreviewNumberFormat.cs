using System;
using System.Globalization;
using System.Text;

namespace TrackpadForceClick
{
    internal static class ExcelPreviewNumberFormat
    {
        internal static string Display(string value, int id, string custom, bool date1904)
        {
            double number;
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) ||
                double.IsNaN(number) || double.IsInfinity(number)) return value;
            var culture = CultureInfo.CurrentCulture;
            try
            {
                if (!string.IsNullOrEmpty(custom))
                {
                    if (custom.Length > 128) return value;
                    if (custom.Equals("[h]:mm:ss", StringComparison.OrdinalIgnoreCase)) return Duration(number, culture);
                    string clean = Clean(custom);
                    string date = DatePattern(clean);
                    if (date != null) return Date(number, date1904).ToString(date, culture);
                    return string.IsNullOrEmpty(clean) || clean.Equals("General", StringComparison.OrdinalIgnoreCase)
                        ? value : number.ToString(clean, culture);
                }
                switch (id)
                {
                    case 1: return number.ToString("0", culture);
                    case 2: return number.ToString("0.00", culture);
                    case 3: return number.ToString("#,##0", culture);
                    case 4: return number.ToString("#,##0.00", culture);
                    case 5: case 6: return number.ToString("C0", culture);
                    case 7: case 8: return number.ToString("C2", culture);
                    case 9: return number.ToString("0%", culture);
                    case 10: return number.ToString("0.00%", culture);
                    case 11: return number.ToString("0.00E+00", culture);
                    case 14: case 30: return Date(number, date1904).ToString("d", culture);
                    case 15: return Date(number, date1904).ToString("d-MMM-yy", culture);
                    case 16: return Date(number, date1904).ToString("d-MMM", culture);
                    case 17: return Date(number, date1904).ToString("MMM-yy", culture);
                    case 18: return Date(number, date1904).ToString("h:mm tt", culture);
                    case 19: return Date(number, date1904).ToString("h:mm:ss tt", culture);
                    case 20: return Date(number, date1904).ToString("H:mm", culture);
                    case 21: return Date(number, date1904).ToString("H:mm:ss", culture);
                    case 22: return Date(number, date1904).ToString("g", culture);
                    case 37: case 38: return number.ToString("#,##0;(#,##0)", culture);
                    case 39: case 40: return number.ToString("#,##0.00;(#,##0.00)", culture);
                    case 45: return Date(number, date1904).ToString("mm:ss", culture);
                    case 46: return Duration(number, culture);
                    case 47: return Date(number, date1904).ToString("mm:ss.f", culture);
                    case 48: return number.ToString("##0.0E+0", culture);
                    default: return value;
                }
            }
            catch (ArgumentException) { return value; }
            catch (FormatException) { return value; }
            catch (OverflowException) { return value; }
        }

        private static DateTime Date(double number, bool date1904)
        {
            return DateTime.FromOADate(number + (date1904 ? 1462 : number > 0 && number < 60 ? 1 : 0));
        }

        private static string Duration(double number, CultureInfo culture)
        {
            var time = TimeSpan.FromDays(Math.Abs(number));
            return string.Format(culture, "{0}{1:0}:{2:00}:{3:00}", number < 0 ? "-" : "", Math.Floor(time.TotalHours), time.Minutes, time.Seconds);
        }

        private static string Clean(string format)
        {
            var result = new StringBuilder();
            bool quoted = false;
            int sections = 1;
            for (int i = 0; i < format.Length; i++)
            {
                char c = format[i];
                if (c == '"') quoted = !quoted;
                if (c == '\\' && i + 1 < format.Length) { result.Append(c).Append(format[++i]); continue; }
                if (!quoted && (c == '_' || c == '*')) { if (i + 1 < format.Length) i++; continue; }
                if (!quoted && c == ';' && ++sections == 4) break;
                if (!quoted && c == '@') return string.Empty;
                if (!quoted && c == '[')
                {
                    int end = format.IndexOf(']', i + 1);
                    if (end < 0) break;
                    string tag = format.Substring(i + 1, end - i - 1);
                    if (tag.StartsWith("$", StringComparison.Ordinal))
                    {
                        int dash = tag.IndexOf('-');
                        string currency = dash < 0 ? tag.Substring(1) : tag.Substring(1, dash - 1);
                        if (currency.Length > 0) result.Append('"').Append(currency.Replace("\"", "")).Append('"');
                    }
                    i = end;
                    continue;
                }
                if (!quoted && c == '?') c = '#';
                result.Append(c);
            }
            return result.ToString();
        }

        private static string DatePattern(string format)
        {
            var pattern = new StringBuilder();
            bool date = false, quoted = false;
            bool useAmPm = format.IndexOf("AM/PM", StringComparison.OrdinalIgnoreCase) >= 0;
            for (int i = 0; i < format.Length; i++)
            {
                char c = format[i];
                if (c == '"') { quoted = !quoted; pattern.Append(c); continue; }
                if (c == '\\' && i + 1 < format.Length) { pattern.Append(c).Append(format[++i]); continue; }
                if (quoted) { pattern.Append(c); continue; }
                if (c == ';') break;
                if (i + 5 <= format.Length && string.Compare(format, i, "AM/PM", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
                { pattern.Append("tt"); i += 4; date = true; continue; }
                if (c == '0' && i >= 2 && format[i - 1] == '.' && char.ToLowerInvariant(format[i - 2]) == 's')
                {
                    int end = i + 1;
                    while (end < format.Length && format[end] == '0') end++;
                    pattern.Append('f', Math.Min(end - i, 7));
                    i = end - 1;
                    continue;
                }
                char field = char.ToLowerInvariant(c);
                if (field == 'y' || field == 'm' || field == 'd' || field == 'h' || field == 's')
                {
                    int end = i + 1;
                    while (end < format.Length && char.ToLowerInvariant(format[end]) == field) end++;
                    if (field == 'm')
                    {
                        bool minutes = (i > 0 && format[i - 1] == ':') || (end < format.Length && format[end] == ':');
                        field = minutes ? 'm' : 'M';
                    }
                    if (field == 'h' && !useAmPm) field = 'H';
                    pattern.Append(field, Math.Min(end - i, field == 'y' || field == 'd' || field == 'M' ? 4 : 2));
                    date = true;
                    i = end - 1;
                }
                else if (c == '0' || c == '#' || c == '@' || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) return null;
                else pattern.Append(c);
            }
            return date ? (pattern.Length == 1 ? "%" : "") + pattern : null;
        }
    }
}
