using System.Globalization;
using System.Text.RegularExpressions;
using MirDB;

namespace Zircon.DatabaseTools;

/// <summary>Turns field values into text and back, the same way for typing, pasting and copying.</summary>
public static partial class FieldText
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static string Format(FieldModel field, object value)
    {
        switch (value)
        {
            case null: return "";
            case DBObject link: return Profile.Name(link);
            case bool flag: return flag ? "Yes" : "No";
            case TimeSpan time: return time.ToString("c", Culture);
            case DateTime date: return date.ToString("yyyy-MM-dd HH:mm:ss", Culture);
            case decimal number when field.Percent: return (number * 100).ToString("#,##0.##", Culture) + "%";
            case decimal number: return number.ToString("#,##0.############", Culture);
            case System.Collections.BitArray or System.Drawing.Point[]: return "(cells)";
            case Enum: return value.ToString();
            case string text: return text;
            case IFormattable number when field.Kind == FieldKind.Integer: return number.ToString("#,##0", Culture);
            default: return Convert.ToString(value, Culture);
        }
    }

    /// <summary>Like Format, but a link to a record whose name isn't unique also carries its number.</summary>
    public static string FormatForCopy(Session session, FieldModel field, object value)
    {
        string text = Format(field, value);

        if (value is DBObject link && session.GetRecords(field.Type).Count(x => Same(Profile.Name(x), text)) > 1)
            text += $" [#{link.Index}]";

        return text;
    }

    public static bool TryParse(Session session, FieldModel field, string text, out object value, out string problem)
    {
        value = null;
        problem = null;
        text ??= "";

        if (field.Kind is FieldKind.Text or FieldKind.LongText)
        {
            value = text;
            return true;
        }

        text = text.Trim();

        switch (field.Kind)
        {
            case FieldKind.Boolean:
                switch (text.ToLowerInvariant())
                {
                    case "yes" or "true" or "1" or "checked": value = true; return true;
                    case "no" or "false" or "0" or "unchecked" or "": value = false; return true;
                }
                problem = $"'{text}' isn't Yes or No.";
                return false;

            case FieldKind.Integer:
                if (decimal.TryParse(text, NumberStyles.Number, Culture, out decimal whole) && whole == decimal.Truncate(whole))
                    try
                    {
                        value = Convert.ChangeType(whole, field.Type, Culture);
                        return true;
                    }
                    catch (OverflowException)
                    {
                        problem = $"{text} is too big or too small for {field.Caption}.";
                        return false;
                    }
                problem = $"'{text}' isn't a whole number.";
                return false;

            case FieldKind.Decimal:
                if (decimal.TryParse(text.TrimEnd('%', ' '), NumberStyles.Number, Culture, out decimal number))
                {
                    value = Convert.ChangeType(field.Percent || text.EndsWith('%') ? number / 100 : number, field.Type, Culture);
                    return true;
                }
                problem = $"'{text}' isn't a number.";
                return false;

            case FieldKind.Time:
                if (TimeSpan.TryParse(text, Culture, out TimeSpan time))
                {
                    value = time;
                    return true;
                }
                problem = $"'{text}' isn't a time. Use hours:minutes:seconds.";
                return false;

            case FieldKind.Date:
                if (DateTime.TryParse(text, Culture, DateTimeStyles.None, out DateTime date))
                {
                    value = date;
                    return true;
                }
                problem = $"'{text}' isn't a date.";
                return false;

            case FieldKind.Choice or FieldKind.Flags:
                if (Enum.TryParse(field.Type, text, true, out object choice) && (field.Kind == FieldKind.Flags || Enum.IsDefined(field.Type, choice) || IsUsed(session, field, choice)))
                {
                    value = choice;
                    return true;
                }
                problem = $"'{text}' isn't one of the choices for {field.Caption}.";
                return false;

            case FieldKind.Link:
                return TryFind(session, field.Type, text, out value, out problem);
        }

        problem = $"{field.Caption} can't be typed.";
        return false;
    }

    /// <summary>Old records can hold numbers that no longer have a name. Those have to survive a copy and paste.</summary>
    private static bool IsUsed(Session session, FieldModel field, object value) => session.GetRecords(field.Owner).Any(x => value.Equals(field.Get(x)));

    private static bool TryFind(Session session, Type type, string text, out object value, out string problem)
    {
        value = null;
        problem = null;

        if (text.Length == 0) return true;

        if (NumberSuffix().Match(text) is { Success: true } match)
        {
            DBObject numbered = session.FindRecord(type, int.Parse(match.Groups["index"].Value));
            string name = match.Groups["name"].Value.Trim();

            if (numbered == null || name.Length > 0 && !Same(name, Profile.Name(numbered)) && !Same(text, Profile.Name(numbered)))
            {
                problem = $"There is no '{text}'.";
                return false;
            }

            value = numbered;
            return true;
        }

        List<DBObject> matches = session.GetRecords(type).Where(x => Same(Profile.Name(x), text)).Take(2).ToList();

        if (matches.Count == 1)
        {
            value = matches[0];
            return true;
        }

        problem = matches.Count == 0
            ? $"There is no {TypeModel.Of(type).Caption} called '{text}'."
            : $"More than one {TypeModel.Of(type).Caption} is called '{text}'. Add its number, like '{text} [#{matches[0].Index}]'.";
        return false;
    }

    //Some names in the database end with a space, which nobody would notice or type.
    private static bool Same(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(?<name>.*?)\s*\[?#(?<index>\d{1,9})\]?$", RegexOptions.Singleline)]
    private static partial Regex NumberSuffix();
}
