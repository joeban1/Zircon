using System.Collections;
using System.Collections.Concurrent;
using System.Drawing;
using System.Reflection;
using System.Text.RegularExpressions;
using MirDB;

namespace Zircon.DatabaseTools;

public enum FieldKind { Text, LongText, Integer, Decimal, Boolean, Choice, Flags, Time, Date, Link, Region, Other }

public sealed class FieldModel
{
    public required PropertyInfo Property { get; init; }
    public required Type Owner { get; init; }
    public required FieldKind Kind { get; init; }
    public required string Caption { get; init; }
    public required bool Stored { get; init; }
    public required bool Editable { get; init; }
    public bool Percent { get; init; }

    public string Name => Property.Name;
    public Type Type => Property.PropertyType;

    public object Get(DBObject ob) => Property.GetValue(ob);
    public override string ToString() => $"{Owner.Name}.{Name}";
}

public sealed class ChildModel
{
    public required PropertyInfo Property { get; init; }
    public required Type ChildType { get; init; }

    /// <summary>The field on the child that points back here. Setting it is what adds the child to the list.</summary>
    public required PropertyInfo ParentLink { get; init; }
    public required bool Owned { get; init; }
    public required string Caption { get; init; }

    public string Name => Property.Name;

    public List<DBObject> Get(DBObject parent) => ((IEnumerable)Property.GetValue(parent)).Cast<DBObject>().ToList();
}

/// <summary>Everything the editor needs to know about one table.</summary>
public sealed partial class TypeModel
{
    private static readonly ConcurrentDictionary<Type, TypeModel> Cache = new();

    public Type Type { get; }
    public string Caption { get; }
    public bool Editable { get; }

    /// <summary>In display order. Hidden fields are not here.</summary>
    public IReadOnlyList<FieldModel> Fields { get; }

    /// <summary>Every field the file stores, including the hidden ones.</summary>
    public IReadOnlyList<FieldModel> StoredFields { get; }
    public IReadOnlyList<ChildModel> Children { get; }

    private readonly PropertyInfo[] _identity;

    public static TypeModel Of(Type type) => Cache.GetOrAdd(type, x => new TypeModel(x));

    private TypeModel(Type type)
    {
        Type = type;
        Editable = Profile.IsEditable(type);
        Caption = Words(TrimInfo(type.Name));

        StoredFields = new DBMapping(ReferenceCatalog.Assemblies, type).Properties.Select(x => Field(x.Property, true)).ToArray();

        Dictionary<string, int> order = Profile.FieldOrder(type).Select((x, i) => (x, i)).ToDictionary(x => x.x, x => x.i);

        Fields = StoredFields
            .Where(x => !IsHidden(x.Property) && x.Kind != FieldKind.Region)
            .Concat(Profile.CalculatedFields(type).Select(x => Field(type.GetProperty(x), false)))
            .Select((x, i) => (Field: x, Position: x.Name == nameof(DBObject.Index) ? -1 : order.GetValueOrDefault(x.Name, 1000 + i)))
            .OrderBy(x => x.Position)
            .Select(x => x.Field)
            .ToArray();

        Children = type.GetProperties()
            .Where(x => x.PropertyType.IsGenericType && x.PropertyType.GetGenericTypeDefinition() == typeof(DBBindingList<>))
            .Select(Child)
            .ToArray();

        _identity = type.GetProperties().Where(x => x.GetCustomAttribute<IsIdentityAttribute>() != null).ToArray();
    }

    private FieldModel Field(PropertyInfo property, bool stored)
    {
        FieldKind kind = KindOf(property.PropertyType);

        if (kind == FieldKind.Text && Profile.IsLongText(Type, property.Name)) kind = FieldKind.LongText;

        return new FieldModel
        {
            Property = property,
            Owner = Type,
            Kind = kind,
            Caption = Profile.Caption(Type, property.Name) ?? Words(property.Name),
            Stored = stored,
            Editable = stored && Editable && property.SetMethod is { IsPublic: true } && kind != FieldKind.Region && kind != FieldKind.Other
                && !Profile.IsReadOnly(Type, property.Name) && !IsHidden(property),
            Percent = Profile.IsPercent(Type, property.Name)
        };
    }

    private ChildModel Child(PropertyInfo property)
    {
        Type childType = property.PropertyType.GetGenericArguments()[0];
        AssociationAttribute link = property.GetCustomAttribute<AssociationAttribute>()
            ?? throw new InvalidOperationException($"{Type.Name}.{property.Name} has no association.");

        PropertyInfo parent = childType.GetProperties().FirstOrDefault(x =>
                x.PropertyType == Type && x.GetCustomAttribute<AssociationAttribute>()?.Identity == link.Identity)
            ?? throw new InvalidOperationException($"{childType.Name} has no link back to {Type.Name}.{property.Name}.");

        return new ChildModel
        {
            Property = property,
            ChildType = childType,
            ParentLink = parent,
            Owned = Profile.IsOwned(Type, property.Name),
            Caption = Words(property.Name).Replace(" Info ", " ")
        };
    }

    /// <summary>Retired fields must stay out of reach: setting an old one can overwrite the field that replaced it.</summary>
    public static bool IsHidden(PropertyInfo property)
    {
        return property.GetCustomAttribute<ObsoleteAttribute>() != null || Profile.IsHidden(property.ReflectedType, property.Name);
    }

    private static FieldKind KindOf(Type type)
    {
        if (type.IsSubclassOf(typeof(DBObject))) return FieldKind.Link;
        if (type.IsEnum) return type.GetCustomAttribute<FlagsAttribute>() != null ? FieldKind.Flags : FieldKind.Choice;
        if (type == typeof(string)) return FieldKind.Text;
        if (type == typeof(bool)) return FieldKind.Boolean;
        if (type == typeof(decimal) || type == typeof(double) || type == typeof(float)) return FieldKind.Decimal;
        if (type == typeof(TimeSpan)) return FieldKind.Time;
        if (type == typeof(DateTime)) return FieldKind.Date;
        if (type == typeof(BitArray) || type == typeof(Point[])) return FieldKind.Region;
        if (type.IsPrimitive && type != typeof(char)) return FieldKind.Integer;

        return FieldKind.Other;
    }

    public FieldModel Field(string name) => StoredFields.FirstOrDefault(x => x.Name == name);

    public string IdentityName(DBObject ob)
    {
        if (_identity.FirstOrDefault(x => x.PropertyType == typeof(string)) is { } text)
            return (string)text.GetValue(ob);

        return string.Join(", ", _identity.Select(x => x.GetValue(ob) switch
        {
            null => "",
            DBObject link => Profile.Name(link),
            object value => value.ToString()
        }));
    }

    private static string TrimInfo(string name) => name.EndsWith("Info") && name.Length > 4 ? name[..^4] : name.Replace("InfoStat", "Stat");

    public static string Words(string name) => WordBreak().Replace(name, " ");

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z](?!$))")]
    private static partial Regex WordBreak();
}
