using System.Reflection;
using System.Runtime.Loader;
using System.Text;

// Compares the public surface of every packable Runesvaner assembly with a checked-in baseline.
//   dotnet run --project tools/Runesvaner.PublicApiBaseline -c Release -- --check api
//   dotnet run --project tools/Runesvaner.PublicApiBaseline -c Release -- --write api
// Any added, removed, or changed public symbol changes the generated text and fails --check.

var mode = args.Length > 0 ? args[0] : "--check";
var baselineDirectory = Path.GetFullPath(args.Length > 1 ? args[1] : "api");

var assemblyNames = new[]
{
    "Runesvaner.Abstractions",
    "Runesvaner",
    "Runesvaner.MicrosoftExtensionsAI",
    "Runesvaner.SemanticKernel",
    "Runesvaner.VectorData",
    "Runesvaner.Http",
    "Runesvaner.Storage.Jsonl",
    "Runesvaner.Storage.Sqlite",
    "Runesvaner.Exporters.OpenTelemetry",
    "Runesvaner.Extensions.DependencyInjection",
};

var baseDirectory = AppContext.BaseDirectory;
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    var candidate = Path.Combine(baseDirectory, name.Name + ".dll");
    return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
};

var generated = new SortedDictionary<string, string>(StringComparer.Ordinal);
foreach (var name in assemblyNames)
{
    var path = Path.Combine(baseDirectory, name + ".dll");
    if (!File.Exists(path))
    {
        Console.Error.WriteLine($"Missing assembly {path}");
        return 2;
    }

    var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
    generated[name] = SurfaceWriter.Write(assembly);
}

if (mode == "--write")
{
    Directory.CreateDirectory(baselineDirectory);
    foreach (var (name, text) in generated)
    {
        File.WriteAllText(Path.Combine(baselineDirectory, name + ".api.txt"), text, new UTF8Encoding(false));
    }

    // Remove stale baseline files for assemblies that no longer exist.
    foreach (var file in Directory.EnumerateFiles(baselineDirectory, "*.api.txt"))
    {
        var name = Path.GetFileName(file)[..^".api.txt".Length];
        if (!generated.ContainsKey(name))
        {
            File.Delete(file);
        }
    }

    Console.WriteLine($"Wrote {generated.Count} API baselines to {baselineDirectory}.");
    return 0;
}

if (mode != "--check")
{
    Console.Error.WriteLine("Usage: Runesvaner.PublicApiBaseline [--check|--write] [baseline-directory]");
    return 2;
}

var failed = false;
foreach (var (name, text) in generated)
{
    var file = Path.Combine(baselineDirectory, name + ".api.txt");
    if (!File.Exists(file))
    {
        Console.Error.WriteLine($"{name}: missing baseline {file}. Run with --write to create it.");
        failed = true;
        continue;
    }

    var baseline = File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal);
    if (baseline == text)
    {
        continue;
    }

    failed = true;
    Console.Error.WriteLine($"{name}: public API differs from baseline {Path.GetRelativePath(Environment.CurrentDirectory, file)}");
    ReportDiff(baseline.Split('\n'), text.Split('\n'));
}

if (failed)
{
    Console.Error.WriteLine("Update the baseline deliberately (run with --write) and bump the version if this is a breaking change.");
    return 1;
}

Console.WriteLine($"Public API matches the baseline ({generated.Count} assemblies).");
return 0;

static void ReportDiff(string[] expected, string[] actual)
{
    var expectedSet = new HashSet<string>(expected.Where(line => line.Length > 0), StringComparer.Ordinal);
    var actualSet = new HashSet<string>(actual.Where(line => line.Length > 0), StringComparer.Ordinal);
    var removed = expectedSet.Except(actualSet).OrderBy(line => line, StringComparer.Ordinal).Take(50).ToArray();
    var added = actualSet.Except(expectedSet).OrderBy(line => line, StringComparer.Ordinal).Take(50).ToArray();

    foreach (var line in removed)
    {
        Console.Error.WriteLine($"  - {line}");
    }

    foreach (var line in added)
    {
        Console.Error.WriteLine($"  + {line}");
    }

    if (removed.Length + added.Length > 100)
    {
        Console.Error.WriteLine("  ... (first 50 removals and additions shown)");
    }
}

internal static class SurfaceWriter
{
    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    public static string Write(Assembly assembly)
    {
        var lines = new SortedSet<string>(StringComparer.Ordinal);
        Type[] types;

        try
        {
            types = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            types = exception.Types.Where(type => type is { IsPublic: true } || type is { IsNestedPublic: true })
                .Select(type => type!)
                .ToArray();
        }

        foreach (var type in types.OrderBy(FormatType, StringComparer.Ordinal))
        {
            WriteType(type, lines);
        }

        var builder = new StringBuilder();
        builder.Append("# Public API baseline for ").Append(assembly.GetName().Name).Append('\n');
        builder.Append("# Generated by tools/Runesvaner.PublicApiBaseline. Do not edit by hand; run with --write.\n");

        foreach (var line in lines)
        {
            builder.Append(line).Append('\n');
        }

        return builder.ToString();
    }

    private static void WriteType(Type type, SortedSet<string> lines)
    {
        var kind = type.IsInterface ? "interface"
            : type.IsEnum ? "enum"
            : type.IsValueType ? "struct"
            : typeof(Delegate).IsAssignableFrom(type) ? "delegate"
            : "class";

        var modifiers = new List<string>();
        if (type.IsAbstract && type.IsSealed && kind == "class")
        {
            modifiers.Add("static");
        }
        else
        {
            if (type.IsAbstract && kind != "interface") modifiers.Add("abstract");
            if (type.IsSealed && kind == "class") modifiers.Add("sealed");
        }

        var baseType = type.BaseType is { } parent && parent != typeof(object) && parent != typeof(ValueType) && parent != typeof(Enum)
            ? " : " + FormatType(parent)
            : string.Empty;
        var interfaces = type.GetInterfaces().Select(FormatType).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var interfacePart = interfaces.Length == 0 ? string.Empty : " implements " + string.Join(", ", interfaces);
        var genericParameters = type.IsGenericTypeDefinition
            ? "<" + string.Join(", ", type.GetGenericArguments().Select(argument => argument.Name)) + ">"
            : string.Empty;

        lines.Add($"type {FormatType(type)}{genericParameters} : {string.Join(' ', modifiers)} {kind}{baseType}{interfacePart}".Trim());

        if (type.IsEnum)
        {
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static).OrderBy(field => field.Name, StringComparer.Ordinal))
            {
                lines.Add($"  enum-member {field.Name} = {field.GetRawConstantValue()}");
            }

            return;
        }

        if (typeof(Delegate).IsAssignableFrom(type))
        {
            var invoke = type.GetMethod("Invoke");
            if (invoke is not null)
            {
                lines.Add($"  invoke {FormatMethod(invoke, "public")}");
            }

            return;
        }

        foreach (var method in type.GetConstructors(Declared))
        {
            var accessibility = Accessibility(method);
            if (accessibility is not null)
            {
                var parameters = FormatParameters(method.GetParameters());
                lines.Add($"  ctor {accessibility} ({parameters})");
            }
        }

        foreach (var field in type.GetFields(Declared))
        {
            if (field.IsSpecialName || field.Name.Contains('<'))
            {
                continue;
            }

            var accessibility = Accessibility(field);
            if (accessibility is not null && !field.IsLiteral)
            {
                var staticModifier = field.IsStatic ? "static " : string.Empty;
                var readOnlyModifier = field.IsInitOnly ? "readonly " : string.Empty;
                lines.Add($"  field {accessibility} {staticModifier}{readOnlyModifier}{FormatType(field.FieldType)} {field.Name}");
            }
        }

        foreach (var property in type.GetProperties(Declared))
        {
            if (property.GetMethod is { } getter && Accessibility(getter) is null &&
                property.SetMethod is { } setter && Accessibility(setter) is null)
            {
                continue;
            }

            if (property.GetMethod is null && property.SetMethod is null)
            {
                continue;
            }

            var parts = new List<string>();
            if (property.GetMethod is { } get) parts.Add($"get:{Accessibility(get) ?? "private"}");
            if (property.SetMethod is { } set) parts.Add($"set:{Accessibility(set) ?? "private"}");
            var indexers = property.GetIndexParameters();
            var name = indexers.Length > 0 ? $"this[{FormatParameters(indexers)}]" : property.Name;
            lines.Add($"  property {FormatType(property.PropertyType)} {name} {{ {string.Join(", ", parts)} }}");
        }

        foreach (var method in type.GetMethods(Declared))
        {
            if (method.IsSpecialName)
            {
                if (!method.Name.StartsWith("op_", StringComparison.Ordinal))
                {
                    continue;
                }
            }

            var accessibility = Accessibility(method);
            if (accessibility is null)
            {
                continue;
            }

            lines.Add($"  method {FormatMethod(method, accessibility)}");
        }

        foreach (var @event in type.GetEvents(Declared))
        {
            var accessor = @event.AddMethod ?? @event.RemoveMethod;
            if (accessor is not null && Accessibility(accessor) is not null)
            {
                lines.Add($"  event {FormatType(@event.EventHandlerType!)} {@event.Name}");
            }
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public))
        {
            lines.Add($"  nested {FormatType(nested)}");
        }
    }

    private static string FormatMethod(MethodInfo method, string accessibility)
    {
        var modifiers = new List<string> { accessibility };
        if (method.IsStatic) modifiers.Add("static");
        if (method.IsAbstract) modifiers.Add("abstract");
        else if (method.IsVirtual && !method.IsFinal) modifiers.Add("virtual");

        var generic = method.IsGenericMethodDefinition
            ? "<" + string.Join(", ", method.GetGenericArguments().Select(argument => argument.Name)) + ">"
            : string.Empty;
        var parameters = FormatParameters(method.GetParameters());
        return $"{string.Join(' ', modifiers)} {FormatType(method.ReturnType)} {method.Name}{generic}({parameters})";
    }

    private static string FormatParameters(ParameterInfo[] parameters)
        => string.Join(
            ", ",
            parameters.Select(parameter =>
            {
                var prefix = parameter.ParameterType.IsByRef
                    ? (parameter.IsOut ? "out " : parameter.IsIn ? "in " : "ref ")
                    : string.Empty;
                var type = parameter.ParameterType.IsByRef
                    ? parameter.ParameterType.GetElementType()!
                    : parameter.ParameterType;
                return prefix + FormatType(type) + " " + parameter.Name;
            }));

    private static string? Accessibility(MethodBase method)
    {
        if (method.IsPublic) return "public";
        if (method.IsFamily) return "protected";
        if (method.IsFamilyOrAssembly) return "protected internal";
        return null;
    }

    private static string? Accessibility(FieldInfo field)
    {
        if (field.IsPublic) return "public";
        if (field.IsFamily) return "protected";
        if (field.IsFamilyOrAssembly) return "protected internal";
        return null;
    }

    private static string FormatType(Type type)
    {
        if (type.IsByRef)
        {
            return FormatType(type.GetElementType()!) + "&";
        }

        if (type.IsPointer)
        {
            return FormatType(type.GetElementType()!) + "*";
        }

        if (type.IsArray)
        {
            return FormatType(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        }

        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        if (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition();
            var name = (definition.FullName ?? definition.Name).Replace('+', '.');
            var tick = name.IndexOf('`');
            if (tick >= 0)
            {
                name = name[..tick];
            }

            return name + "<" + string.Join(", ", type.GetGenericArguments().Select(FormatType)) + ">";
        }

        return (type.FullName ?? type.Name).Replace('+', '.');
    }
}
