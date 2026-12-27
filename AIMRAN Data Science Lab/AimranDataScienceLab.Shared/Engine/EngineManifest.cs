using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AimranDataScienceLab.Engine;

/// <summary>
/// One engine's declarative facts, loaded from <c>engines.json</c> — the single source of truth
/// for engine ports, launch commands, health paths, and timeouts (design spec P1, §4).
/// </summary>
/// <remarks>
/// This doubles as the JSON DTO. Members are intentionally non-<c>required</c> so a malformed file
/// parses and then fails <see cref="EngineManifest"/> validation with a precise, engine-named
/// message (spec P3 — fail loud and diagnosably) rather than an opaque serializer exception.
/// </remarks>
public sealed record EngineManifestEntry
{
    /// <summary>Stable engine id (<c>python</c>, <c>rust</c>, <c>r</c>). Case-insensitive.</summary>
    public string Id { get; init; } = "";

    /// <summary>Human-facing name for status surfaces.</summary>
    public string DisplayName { get; init; } = "";

    /// <summary>Port the engine listens on unless overridden at runtime.</summary>
    public int DefaultPort { get; init; }

    /// <summary>Relative health endpoint that must return 2xx once the engine is ready.</summary>
    public string HealthPath { get; init; } = "/health";

    /// <summary>
    /// Executable to launch. A bare command (no path separator, e.g. <c>Rscript</c>) is resolved
    /// from <c>PATH</c>; otherwise it is resolved relative to the engine root.
    /// </summary>
    public string Executable { get; init; } = "";

    /// <summary>
    /// Launch arguments. The token <c>{port}</c> is substituted with the resolved port at launch —
    /// this is what makes port override uniform across engines.
    /// </summary>
    public string[] Args { get; init; } = Array.Empty<string>();

    /// <summary>Working directory for the process, relative to the engine root.</summary>
    public string WorkingDirectory { get; init; } = "";

    /// <summary>How long to wait for the engine to answer its health check before giving up.</summary>
    public int StartupTimeoutSeconds { get; init; } = 30;

    /// <summary>Per-request timeout hint for typed HTTP clients.</summary>
    public int RequestTimeoutSeconds { get; init; } = 60;

    /// <summary>When true, a failure to start is surfaced prominently rather than silently tolerated.</summary>
    public bool Required { get; init; }

    /// <summary>When true, the engine is auto-restarted with backoff if it exits unexpectedly.</summary>
    public bool Supervised { get; init; }
}

/// <summary>
/// The parsed, validated engine manifest. Resolve via <see cref="Resolve"/>, which prefers an
/// external <c>engines.json</c> (so operators can change a port with no recompile — spec §4 gate)
/// and falls back to the copy embedded in this assembly (so a missing file never crashes a host —
/// spec P7).
/// </summary>
public sealed class EngineManifest
{
    /// <summary>Conventional file name for an external override manifest.</summary>
    public const string FileName = "engines.json";

    private readonly Dictionary<string, EngineManifestEntry> _byId;

    /// <summary>All engine entries, in declaration order.</summary>
    public IReadOnlyList<EngineManifestEntry> Engines { get; }

    /// <summary>Where this manifest was loaded from (a file path, or <c>"embedded"</c>). For diagnostics.</summary>
    public string Source { get; }

    private EngineManifest(IReadOnlyList<EngineManifestEntry> engines, string source)
    {
        Engines = engines;
        Source = source;
        _byId = engines.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Look up an engine by id, throwing a clear error if absent.</summary>
    public EngineManifestEntry Get(string id) =>
        _byId.TryGetValue(id, out var entry)
            ? entry
            : throw new EngineManifestException(
                $"Engine manifest ({Source}) defines no engine with id '{id}'. Known ids: {string.Join(", ", _byId.Keys)}.");

    /// <summary>Try to look up an engine by id.</summary>
    public bool TryGet(string id, out EngineManifestEntry entry) => _byId.TryGetValue(id, out entry!);

    /// <summary>
    /// Resolve the manifest. An external <c>engines.json</c> in <paramref name="engineRoot"/> (or beside
    /// the running app) wins so it is operator-editable; otherwise the embedded default is used.
    /// </summary>
    public static EngineManifest Resolve(string? engineRoot)
    {
        foreach (var candidate in ExternalCandidatePaths(engineRoot))
        {
            if (File.Exists(candidate))
            {
                return LoadFromFile(candidate);
            }
        }
        return LoadEmbeddedDefault();
    }

    private static IEnumerable<string> ExternalCandidatePaths(string? engineRoot)
    {
        if (!string.IsNullOrWhiteSpace(engineRoot))
        {
            yield return Path.Combine(engineRoot, FileName);
        }
        yield return Path.Combine(AppContext.BaseDirectory, FileName);
    }

    /// <summary>Load and validate a manifest from an external file (fails loud on read/parse error).</summary>
    public static EngineManifest LoadFromFile(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            throw new EngineManifestException($"Failed to read engine manifest '{path}': {ex.Message}", ex);
        }
        return Parse(json, path);
    }

    /// <summary>Load and validate the manifest embedded in this assembly (the compiled-in default).</summary>
    public static EngineManifest LoadEmbeddedDefault()
    {
        var assembly = typeof(EngineManifest).Assembly;

        // Resolve by suffix so the logical resource name is immune to RootNamespace differences.
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(FileName, StringComparison.OrdinalIgnoreCase))
            ?? throw new EngineManifestException(
                $"The embedded engine manifest ('{FileName}') is missing from assembly '{assembly.GetName().Name}'. " +
                "This is a packaging error: engines.json must be included as an <EmbeddedResource>.");

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new EngineManifestException($"Embedded resource '{resourceName}' could not be opened.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd(), "embedded");
    }

    /// <summary>Parse and validate manifest JSON from any source.</summary>
    public static EngineManifest Parse(string json, string source)
    {
        EngineManifestFile? file;
        try
        {
            file = JsonSerializer.Deserialize<EngineManifestFile>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new EngineManifestException($"Engine manifest ({source}) is not valid JSON: {ex.Message}", ex);
        }

        if (file?.Engines is null || file.Engines.Count == 0)
        {
            throw new EngineManifestException($"Engine manifest ({source}) defines no engines.");
        }

        Validate(file.Engines, source);
        return new EngineManifest(file.Engines, source);
    }

    private static void Validate(IReadOnlyList<EngineManifestEntry> engines, string source)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var portOwners = new Dictionary<int, string>();

        foreach (var entry in engines)
        {
            if (string.IsNullOrWhiteSpace(entry.Id))
            {
                throw new EngineManifestException($"Engine manifest ({source}): an entry is missing its 'id'.");
            }
            if (!seenIds.Add(entry.Id))
            {
                throw new EngineManifestException($"Engine manifest ({source}): duplicate engine id '{entry.Id}'.");
            }
            if (string.IsNullOrWhiteSpace(entry.Executable))
            {
                throw new EngineManifestException($"Engine manifest ({source}): engine '{entry.Id}' is missing 'executable'.");
            }
            if (entry.DefaultPort is < 1 or > 65535)
            {
                throw new EngineManifestException(
                    $"Engine manifest ({source}): engine '{entry.Id}' has invalid defaultPort {entry.DefaultPort} (must be 1-65535).");
            }
            if (portOwners.TryGetValue(entry.DefaultPort, out var otherId))
            {
                throw new EngineManifestException(
                    $"Engine manifest ({source}): engines '{otherId}' and '{entry.Id}' both claim port {entry.DefaultPort}.");
            }
            portOwners[entry.DefaultPort] = entry.Id;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed record EngineManifestFile
    {
        [JsonPropertyName("engines")]
        public List<EngineManifestEntry>? Engines { get; init; }
    }
}

/// <summary>Thrown when <c>engines.json</c> is missing, unreadable, or malformed (spec P3 — fail loud).</summary>
public sealed class EngineManifestException : Exception
{
    public EngineManifestException(string message, Exception? inner = null) : base(message, inner) { }
}
