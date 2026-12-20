using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using NuGet.Frameworks;
using NuGet.LibraryModel;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Dependencies;

internal static class RestoredPackageAssets
{
    // NuGet expands BuildTransitive to Build | BuildTransitive even when reading
    // effective flags from which restore has already subtracted ExcludeAssets.
    public static void Apply(ReadOnlyMemory<byte> snapshot, PackageSpec spec)
    {
        if (snapshot.Span.StartsWith(Encoding.UTF8.Preamble))
        {
            snapshot = snapshot[Encoding.UTF8.Preamble.Length..];
        }

        using JsonDocument document = JsonDocument.Parse(snapshot,
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        JsonElement project = Property(document.RootElement, "project");
        JsonElement frameworks = Property(project, "frameworks");
        var remaining = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < spec.TargetFrameworks.Count; i++)
        {
            var framework = spec.TargetFrameworks[i];
            if (!remaining.TryAdd(framework.FrameworkName.GetShortFolderName(), i))
            {
                throw Invalid(framework.FrameworkName.ToString());
            }
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty entry in ObjectProperties(frameworks, "frameworks"))
        {
            string? embedded = OptionalName(entry.Value, "framework");
            string? alias = OptionalName(entry.Value, "targetAlias");
            NuGetFramework key = ParseFramework(entry.Name);
            NuGetFramework identity = embedded is null ? key : ParseFramework(embedded);
            if (!identity.IsSpecificFramework ||
                !remaining.Remove(identity.GetShortFolderName(), out int index))
            {
                throw Invalid(entry.Name);
            }

            bool keyIsAlias = entry.Name.Equals(alias, StringComparison.OrdinalIgnoreCase);
            if (!names.Add(entry.Name) || (!keyIsAlias && !NuGetFramework.Comparer.Equals(key, identity)))
            {
                throw Invalid(entry.Name);
            }

            if (alias is not null && (!MatchesAlias(alias, identity) || (!keyIsAlias && !names.Add(alias))))
            {
                throw Invalid(alias);
            }

            var framework = spec.TargetFrameworks[index];
            if (!NuGetFramework.Comparer.Equals(identity, framework.FrameworkName) ||
                !string.Equals(alias ?? string.Empty, framework.TargetAlias, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid(entry.Name);
            }

            spec.TargetFrameworks[index] = ReadDependencies(
                Property(entry.Value, "dependencies"), framework);
        }

        if (remaining.Count != 0)
        {
            throw Invalid("frameworks");
        }
    }

    private static NuGetFramework ParseFramework(string name)
    {
        try
        {
            return NuGetFramework.Parse(name);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException($"Invalid restored framework '{name}'. Run 'dotnet restore'.", exception);
        }
    }

    private static string? OptionalName(JsonElement framework, string property)
    {
        JsonElement element = Property(framework, property);
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        string? value = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        return string.IsNullOrWhiteSpace(value) ? throw Invalid(property) : value;
    }

    private static bool MatchesAlias(string alias, NuGetFramework identity)
    {
        // An explicit alias can be opaque or omit the SDK-selected platform
        // version. A different concrete TFM must never redirect another entry.
        NuGetFramework parsed = ParseFramework(alias);
        return parsed.IsUnsupported || NuGetFramework.Comparer.Equals(parsed, identity) ||
            (identity.HasPlatform && NuGetFramework.Comparer.Equals(parsed,
                new NuGetFramework(identity.Framework, identity.Version, identity.Platform, FrameworkConstants.EmptyVersion)));
    }

    private static TargetFrameworkInformation ReadDependencies(
        JsonElement dependencies, TargetFrameworkInformation framework)
    {
        var remaining = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < framework.Dependencies.Length; i++)
        {
            var dependency = framework.Dependencies[i];
            if (!remaining.TryAdd(dependency.Name, i))
            {
                throw Invalid(dependency.Name);
            }
        }

        ImmutableArray<LibraryDependency>.Builder? corrected = null;
        if (dependencies.ValueKind != JsonValueKind.Undefined)
        {
            foreach (JsonProperty entry in ObjectProperties(dependencies, "dependencies"))
            {
                // NuGet writes the effective inclusion set after applying exclusions.
                if (!remaining.Remove(entry.Name, out int index) ||
                    Property(entry.Value, "exclude").ValueKind != JsonValueKind.Undefined)
                {
                    throw Invalid(entry.Name);
                }

                var dependency = framework.Dependencies[index];
                var include = ReadFlags(entry.Value, "include", LibraryIncludeFlags.All);
                if (include != dependency.IncludeType)
                {
                    // Only the known BuildTransitive expansion can be reconciled safely.
                    if ((include & LibraryIncludeFlags.BuildTransitive) == 0 ||
                        (include | LibraryIncludeFlags.Build) != dependency.IncludeType)
                    {
                        throw Invalid(entry.Name);
                    }

                    corrected ??= framework.Dependencies.ToBuilder();
                    corrected[index] = new LibraryDependency(dependency) { IncludeType = include };
                }

                if (ReadFlags(entry.Value, "suppressParent", LibraryIncludeFlagUtils.DefaultSuppressParent)
                    != dependency.SuppressParent)
                {
                    throw Invalid(entry.Name);
                }
            }
        }

        if (remaining.Count != 0)
        {
            throw Invalid($"dependencies for {framework.FrameworkName}");
        }

        return corrected is null
            ? framework
            : new TargetFrameworkInformation(framework) { Dependencies = corrected.MoveToImmutable() };
    }

    private static LibraryIncludeFlags ReadFlags(JsonElement dependency, string name, LibraryIncludeFlags omitted)
    {
        JsonElement value = Property(dependency, name);
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            return omitted;
        }

        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string text)
        {
            throw Invalid(name);
        }

        LibraryIncludeFlags flags = LibraryIncludeFlags.None;
        string[] tokens = text.Split(',', StringSplitOptions.TrimEntries);
        foreach (string token in tokens)
        {
            if (!Enum.TryParse(token, ignoreCase: true, out LibraryIncludeFlags flag) ||
                !token.Equals(Enum.GetName(flag), StringComparison.OrdinalIgnoreCase) ||
                (tokens.Length > 1 && flag is LibraryIncludeFlags.All or LibraryIncludeFlags.None) ||
                (flags & flag) != 0)
            {
                throw Invalid(name);
            }

            flags |= flag;
        }

        return flags;
    }

    private static JsonElement Property(JsonElement parent, string name)
    {
        JsonElement value = default;
        foreach (JsonProperty property in ObjectProperties(parent, name))
        {
            if (property.NameEquals(name))
            {
                value = property.Value;
            }
            else if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid(name);
            }
        }

        return value;
    }

    private static JsonElement.ObjectEnumerator ObjectProperties(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object ? element.EnumerateObject() : throw Invalid(name);

    private static InvalidDataException Invalid(string name) =>
        new($"Invalid or ambiguous restored asset metadata for '{name}'. Run 'dotnet restore'.");
}
