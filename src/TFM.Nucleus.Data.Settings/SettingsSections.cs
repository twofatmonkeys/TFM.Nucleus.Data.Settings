using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings;

/// <summary>How a setting is edited.</summary>
public enum SettingFieldKind
{
    Text,
    Boolean,
    Integer,
    Decimal,
    Duration,
    Choice,

    /// <summary>A list of scalars, edited one value per line and stored as <c>Key:0</c>, <c>Key:1</c>, ...</summary>
    List,

    /// <summary>A stored path that matches no property of the section's options class.</summary>
    Raw,
}

/// <summary>Where a setting's effective value comes from.</summary>
public enum SettingSource
{
    /// <summary>No source sets it: the options class's own default applies.</summary>
    Default,

    /// <summary>Another configuration source, named by <see cref="SettingField.SourceName"/>.</summary>
    Configuration,

    /// <summary>The stored settings.</summary>
    Database,
}

/// <summary>One setting of a section as an editor shows it. A secret never carries its value.</summary>
public sealed record SettingField
{
    /// <summary>The whole configuration path.</summary>
    public required string Key { get; init; }

    /// <summary>The path below the section.</summary>
    public required string Name { get; init; }

    public required string Label { get; init; }
    public string? Description { get; init; }
    public SettingFieldKind Kind { get; init; }

    /// <summary>The values a <see cref="SettingFieldKind.Choice"/> takes.</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];

    public bool IsSecret { get; init; }
    public bool IsRequired { get; init; }

    /// <summary>The options class's own default, a list's values one per line. Null for a secret.</summary>
    public string? DefaultValue { get; init; }

    /// <summary>The effective value, a list's values one per line. Null for a secret and for a value no source sets.</summary>
    public string? Value { get; init; }

    /// <summary>Whether any source sets it, which is all a secret reports.</summary>
    public bool HasValue { get; init; }

    public SettingSource Source { get; init; }

    /// <summary>The source by name: "Database", "Default", or the other configuration provider.</summary>
    public string SourceName { get; init; } = "";

    /// <summary>Whether the scope being edited stores it, so it can be cleared there.</summary>
    public bool IsStored { get; init; }

    /// <summary>
    /// Whether the value can be copied into the scope being edited
    /// (<see cref="SettingChange.FromConfiguration"/>): it comes from another configuration source,
    /// such as an environment variable, and the scope does not store the setting yet. Once copied, the
    /// stored value is the one read and the other source's can be removed.
    /// </summary>
    public bool CanCopy { get; init; }

    /// <summary>The scope whose stored row supplies the value; null when the value is not a stored one.</summary>
    public SettingScope? Scope { get; init; }

    /// <summary>
    /// A more specific scope of this process that stores the path too, so a value saved in the
    /// scope being edited is not the one the application reads. Null when there is none.
    /// </summary>
    public SettingScope? OverriddenBy { get; init; }
}

/// <summary>A registered section by name. <c>HasUserSettings</c> says whether any of its settings is opened to users.</summary>
public sealed record SettingsSectionInfo(string Name, string Title, bool RequiresRestart, bool HasUserSettings);

/// <summary>A section and its settings as one scope sees them.</summary>
public sealed record SettingsSectionView(string Name, string Title, bool RequiresRestart, SettingScope Scope, IReadOnlyList<SettingField> Fields);

/// <summary>A change to one setting. A null <see cref="Value"/> clears the stored row.</summary>
/// <param name="Key">The whole configuration path.</param>
/// <param name="Value">The new value, a list's values one per line; null to clear.</param>
/// <param name="IsSecret">Marks a path that matches no property as a secret. A property registered as a secret is one whatever this says.</param>
public sealed record SettingChange(string Key, string? Value, bool IsSecret = false)
{
    /// <summary>
    /// Stores the value the setting has now in the other configuration sources (an environment
    /// variable, a settings file), in place of <see cref="Value"/>, which is ignored. It lets a value
    /// be moved into the stored settings without being typed again, and a secret without ever being
    /// shown: the value is read where it is saved and never leaves the server.
    /// </summary>
    public bool FromConfiguration { get; init; }

    /// <summary>A change that copies a setting's value from the other configuration sources into the scope being saved.</summary>
    public static SettingChange Copy(string key) => new(key, null) { FromConfiguration = true };
}

/// <summary>Describes a section while it is registered.</summary>
public sealed class SettingsSectionBuilder<T> where T : class
{
    internal HashSet<string> Secrets { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> UserPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal bool AllUserEditable { get; private set; }
    internal string? TitleText { get; private set; }
    internal bool Restart { get; private set; }

    /// <summary>Marks a property as a secret: encrypted at rest and never shown.</summary>
    public SettingsSectionBuilder<T> Secret<TValue>(Expression<Func<T, TValue>> property) => Secret(PathOf(property));

    /// <summary>Lets every setting of the section be stored per user, secrets excepted.</summary>
    public SettingsSectionBuilder<T> UserEditable()
    {
        AllUserEditable = true;
        return this;
    }

    /// <summary>Lets a property, and anything below it, be stored per user. A secret never is.</summary>
    public SettingsSectionBuilder<T> UserEditable<TValue>(Expression<Func<T, TValue>> property)
    {
        UserPaths.Add(PathOf(property));
        return this;
    }

    private static string PathOf<TValue>(Expression<Func<T, TValue>> property)
    {
        ArgumentNullException.ThrowIfNull(property);
        Stack<string> names = new();
        Expression? node = property.Body;
        while (node is MemberExpression member)
        {
            names.Push(member.Member.Name);
            node = member.Expression;
        }

        if (node is not ParameterExpression || names.Count == 0)
            throw new ArgumentException("Name a property of the options class, such as o => o.ApiKey.", nameof(property));
        return string.Join(':', names);
    }

    /// <summary>Marks a path below the section as a secret, for one that is not a property (a dictionary entry).</summary>
    public SettingsSectionBuilder<T> Secret(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Secrets.Add(name);
        return this;
    }

    /// <summary>The heading an editor shows. The section's name by default.</summary>
    public SettingsSectionBuilder<T> Title(string title)
    {
        TitleText = title;
        return this;
    }

    /// <summary>Says the application reads this section once, so a change applies at the next restart.</summary>
    public SettingsSectionBuilder<T> RequiresRestart(bool requiresRestart = true)
    {
        Restart = requiresRestart;
        return this;
    }
}

/// <summary>A property of a section's options class, reflected once.</summary>
internal sealed record FieldTemplate(
    string Name, string Label, string? Description, SettingFieldKind Kind, IReadOnlyList<string> Choices,
    bool IsSecret, bool IsRequired, string? DefaultValue);

/// <summary>A registered section: its name, its options class and what was said about it.</summary>
internal abstract class SettingsSectionDescriptor(string name, string title, bool requiresRestart, HashSet<string> secrets,
    bool allUserEditable, HashSet<string> userPaths)
{
    private IReadOnlyList<FieldTemplate>? _templates;

    public string Name { get; } = name;
    public string Title { get; } = title;
    public bool RequiresRestart { get; } = requiresRestart;
    public abstract Type OptionsType { get; }

    public bool IsSecret(string relativeName) => secrets.Contains(relativeName);

    /// <summary>Whether any setting of the section can be stored per user.</summary>
    public bool HasUserSettings => allUserEditable || userPaths.Count > 0;

    /// <summary>Whether the path, or a property above it, was opened to users. A secret never is.</summary>
    public bool IsUserEditable(string relativeName)
    {
        if (secrets.Contains(relativeName))
            return false;
        if (allUserEditable)
            return true;

        foreach (string path in userPaths)
        {
            if (NucleusSettingsOptions.IsUnder(relativeName, path))
                return true;
        }

        return false;
    }

    /// <summary>The options class's properties, reflected on first use and kept.</summary>
    public IReadOnlyList<FieldTemplate> Templates => _templates ??= SettingsReflection.Describe(OptionsType, secrets);

    /// <summary>Binds the section of a candidate configuration and returns every rule it breaks.</summary>
    public abstract IReadOnlyList<string> Validate(IServiceProvider services, IConfiguration candidate);

    public override string ToString() => $"{Name} ({OptionsType.Name})";
}

internal sealed class SettingsSectionDescriptor<T>(string name, string title, bool requiresRestart, HashSet<string> secrets,
    bool allUserEditable, HashSet<string> userPaths)
    : SettingsSectionDescriptor(name, title, requiresRestart, secrets, allUserEditable, userPaths) where T : class, new()
{
    public override Type OptionsType => typeof(T);

    /// <summary>
    /// An instance as the host builds it: its own Configure and PostConfigure steps run first, so a
    /// value the host sets in code is there. A current configuration that is already invalid
    /// cannot build one; the bare class is the best that is left.
    /// </summary>
    public static T Create(IServiceProvider services)
    {
        try
        {
            return services.GetService<IOptionsFactory<T>>()?.Create(Options.DefaultName) ?? new T();
        }
        catch (OptionsValidationException)
        {
            return new T();
        }
    }

    public override IReadOnlyList<string> Validate(IServiceProvider services, IConfiguration candidate)
    {
        T options = Create(services);

        try
        {
            candidate.GetSection(Name).Bind(options);
        }
        catch (InvalidOperationException ex)
        {
            return [ex.InnerException is null ? ex.Message : $"{ex.Message} {ex.InnerException.Message}"];
        }

        List<string> errors = [];
        List<ValidationResult> results = [];
        if (!Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true))
            errors.AddRange(results.Select(result => result.ErrorMessage ?? "A value is not valid."));

        foreach (IValidateOptions<T> validator in services.GetServices<IValidateOptions<T>>())
        {
            // The annotations were just checked, with each rule as a line of its own.
            if (validator.GetType().Name.StartsWith("DataAnnotationValidateOptions", StringComparison.Ordinal))
                continue;

            ValidateOptionsResult result = validator.Validate(Options.DefaultName, options);
            if (result.Failed)
                errors.AddRange(result.Failures ?? [result.FailureMessage]);
        }

        return [.. errors.Distinct(StringComparer.Ordinal)];
    }
}

/// <summary>Turns an options class into field templates, and values into configuration text.</summary>
internal static class SettingsReflection
{
    private const int MaxDepth = 6;

    public static IReadOnlyList<FieldTemplate> Describe(Type optionsType, HashSet<string> secrets)
    {
        List<FieldTemplate> templates = [];
        object? defaults = TryCreate(optionsType);
        Walk(optionsType, defaults, "", secrets, templates, 0);
        return templates;
    }

    private static void Walk(Type type, object? instance, string prefix, HashSet<string> secrets, List<FieldTemplate> templates, int depth)
    {
        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || property.GetMethod is null)
                continue;

            string name = prefix.Length == 0 ? property.Name : $"{prefix}:{property.Name}";
            Type propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            object? value = instance is null ? null : TryRead(property, instance);

            if (TryScalarKind(propertyType, out SettingFieldKind kind))
            {
                // A scalar the binder cannot set is not a setting.
                if (property.SetMethod is null || !property.SetMethod.IsPublic)
                    continue;
                templates.Add(Template(property, name, kind, propertyType, secrets, value is null ? null : ToText(value)));
            }
            else if (TryElementType(propertyType, out Type? element) && TryScalarKind(Nullable.GetUnderlyingType(element) ?? element, out _))
            {
                string? text = value is IEnumerable items ? string.Join('\n', items.Cast<object?>().Select(item => item is null ? "" : ToText(item))) : null;
                templates.Add(Template(property, name, SettingFieldKind.List, propertyType, secrets, text));
            }
            else if (depth < MaxDepth && propertyType.IsClass && !typeof(IEnumerable).IsAssignableFrom(propertyType) && !typeof(Delegate).IsAssignableFrom(propertyType))
            {
                Walk(propertyType, value ?? TryCreate(propertyType), name, secrets, templates, depth + 1);
            }
        }
    }

    private static FieldTemplate Template(PropertyInfo property, string name, SettingFieldKind kind, Type type, HashSet<string> secrets, string? defaultValue)
    {
        DisplayAttribute? display = property.GetCustomAttribute<DisplayAttribute>();
        bool secret = secrets.Contains(name) || property.GetCustomAttribute<DataTypeAttribute>()?.DataType == DataType.Password;
        return new FieldTemplate(
            name,
            display?.GetName() ?? name.Replace(":", " / ", StringComparison.Ordinal),
            display?.GetDescription(),
            kind,
            kind == SettingFieldKind.Choice ? Enum.GetNames(type) : [],
            secret,
            property.GetCustomAttribute<RequiredAttribute>() is not null,
            secret ? null : defaultValue);
    }

    private static bool TryScalarKind(Type type, out SettingFieldKind kind)
    {
        kind = SettingFieldKind.Text;
        if (type.IsEnum)
            kind = SettingFieldKind.Choice;
        else if (type == typeof(bool))
            kind = SettingFieldKind.Boolean;
        else if (type == typeof(TimeSpan))
            kind = SettingFieldKind.Duration;
        else if (type == typeof(decimal) || type == typeof(double) || type == typeof(float))
            kind = SettingFieldKind.Decimal;
        else if (type.IsPrimitive && type != typeof(char))
            kind = SettingFieldKind.Integer;
        else if (type != typeof(string) && type != typeof(char) && type != typeof(Guid) && type != typeof(Uri)
            && type != typeof(DateTime) && type != typeof(DateTimeOffset) && type != typeof(DateOnly) && type != typeof(TimeOnly))
            return false;
        return true;
    }

    private static bool TryElementType(Type type, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Type? element)
    {
        element = null;
        if (type.IsArray)
            element = type.GetElementType();
        else if (type.IsGenericType && type.GetGenericArguments().Length == 1 && typeof(IEnumerable).IsAssignableFrom(type))
            element = type.GetGenericArguments()[0];
        return element is not null;
    }

    private static object? TryCreate(Type type)
    {
        try
        {
            return type.IsAbstract || type.GetConstructor(Type.EmptyTypes) is null ? null : Activator.CreateInstance(type);
        }
        catch (Exception ex) when (ex is TargetInvocationException or MemberAccessException)
        {
            return null;
        }
    }

    private static object? TryRead(PropertyInfo property, object instance)
    {
        try
        {
            return property.GetValue(instance);
        }
        catch (TargetInvocationException)
        {
            return null;
        }
    }

    /// <summary>A value as the configuration binder reads it back.</summary>
    private static string ToText(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture),
        DateTime or DateTimeOffset => ((IFormattable)value).ToString("o", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}
