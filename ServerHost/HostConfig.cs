using System.ComponentModel;
using System.Reflection;
using Library;
using Server.Envir;

namespace Zircon.ServerHost;

internal static class HostConfig
{
    private static readonly Assembly ServerAssembly = typeof(Config).Assembly;

    public static void Load()
    {
        ConfigReader.Load(ServerAssembly);
        Config.LoadVersion();

        //The old way to upload a database over HTTP would go around every check, so it stays off here.
        Config.AllowSystemDBSync = false;

        if (!Config.EncryptionEnabled) return;

        byte[] key;

        try
        {
            key = Convert.FromBase64String(Config.EncryptionKey);
        }
        catch (FormatException)
        {
            key = [];
        }

        if (key.Length != 32)
            throw new InvalidOperationException("Database encryption is on, but the key in Server.ini isn't a valid 32 byte base64 key.");

        SEnvir.CryptoKey = key;
        Encryption.SetKey(key);
    }

    public static void Save() => ConfigReader.Save(ServerAssembly);

    /// <summary>What is missing before the server can start. Nothing is ever created in its place.</summary>
    public static List<string> FindProblems()
    {
        List<string> problems = [];

        //Left by a deploy script. Some files may be from one version and some from another.
        if (File.Exists("update.pending")) problems.Add("An update was cut off half way. Run Status.ps1 on your PC, which puts it right.");

        foreach (string file in new[] { @"Database\System.db", @"Database\Users.db", "Server.ini", @"Config\ExperienceList.txt" })
            if (!File.Exists(file)) problems.Add($"{Path.GetFullPath(file)} is missing.");

        if (!Directory.Exists("Translations")) problems.Add($"{Path.GetFullPath("Translations")} is missing.");

        if (string.IsNullOrWhiteSpace(Config.MapPath) || !Directory.Exists(Config.MapPath) || !Directory.EnumerateFiles(Config.MapPath, "*.map").Any())
            problems.Add($"There are no maps in {Config.MapPath}.");

        if (Config.CheckVersion && Config.ClientHash == null)
            problems.Add($"The client file {Config.VersionPath} is missing, so nobody could log in.");

        return problems;
    }
}

/// <summary>Shows the server's static settings in a property grid. Changes only count once they are applied.</summary>
internal sealed class ConfigObject : CustomTypeDescriptor
{
    private static readonly string[] Secret = ["Password", "Key"];

    //Changing these from a list of settings would lock everybody out of the database.
    private static readonly string[] Fixed = [nameof(Config.EncryptionEnabled), nameof(Config.EncryptionKey), nameof(Config.AllowSystemDBSync), nameof(Config.SyncKey), nameof(Config.SyncRemotePreffix)];

    private readonly Dictionary<PropertyInfo, object> _values = [];
    private readonly PropertyDescriptorCollection _properties;

    public ConfigObject()
    {
        List<PropertyDescriptor> list = [];
        string section = null;

        foreach (PropertyInfo property in typeof(Config).GetProperties(BindingFlags.Public | BindingFlags.Static))
        {
            section = property.GetCustomAttribute<ConfigSection>()?.Section ?? section;

            if (section == null || Fixed.Contains(property.Name) || property.GetCustomAttribute<ConfigPropertyIgnore>() != null) continue;

            _values[property] = property.GetValue(null);

            List<Attribute> attributes = [new CategoryAttribute(section), new DisplayNameAttribute(System.Text.RegularExpressions.Regex.Replace(property.Name, "(?<=[a-z])(?=[A-Z])", " "))];
            if (Secret.Any(property.Name.EndsWith)) attributes.Add(new PasswordPropertyTextAttribute(true));

            list.Add(new Descriptor(this, property, [.. attributes]));
        }

        _properties = new PropertyDescriptorCollection([.. list], true);
    }

    public List<PropertyInfo> Changes() => _values.Where(x => !Equals(x.Key.GetValue(null), x.Value)).Select(x => x.Key).ToList();

    /// <summary>Copies the changed values to the server and returns their names.</summary>
    public List<string> Apply()
    {
        List<PropertyInfo> changes = Changes();
        foreach (PropertyInfo property in changes) property.SetValue(null, _values[property]);
        return changes.Select(x => x.Name).ToList();
    }

    public override PropertyDescriptorCollection GetProperties() => _properties;
    public override PropertyDescriptorCollection GetProperties(Attribute[] attributes) => _properties;
    public override object GetPropertyOwner(PropertyDescriptor descriptor) => this;

    private sealed class Descriptor(ConfigObject owner, PropertyInfo property, Attribute[] attributes) : PropertyDescriptor(property.Name, attributes)
    {
        public override Type ComponentType => typeof(ConfigObject);
        public override Type PropertyType => property.PropertyType;
        public override bool IsReadOnly => false;
        public override bool CanResetValue(object component) => true;
        public override void ResetValue(object component) => owner._values[property] = property.GetValue(null);
        public override object GetValue(object component) => owner._values[property];
        public override void SetValue(object component, object value) => owner._values[property] = value;

        //Bold means changed but not applied.
        public override bool ShouldSerializeValue(object component) => !Equals(property.GetValue(null), owner._values[property]);
    }
}
