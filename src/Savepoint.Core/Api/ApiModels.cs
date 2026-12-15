using System.Text.Json;
using System.Text.Json.Serialization;

namespace Savepoint.Core.Api;

/// <summary>JSON settings matching the server: snake_case, nulls written explicitly.</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
    };
}

public static class VersionTypes
{
    public const string Session = "session";
    public const string Checkpoint = "checkpoint";
    public const string Manual = "manual";
    public const string Offline = "offline";
    public const string PreRestore = "pre_restore";
    public const string Promoted = "promoted";
}

public static class SyncModes
{
    public const string Auto = "auto";
    public const string Manual = "manual";
}

public sealed record MachineInfo(string Id, string Name, DateTimeOffset ServerTime, long? ClockSkewMs);

public sealed record GameRoot(string Alias, string PathTemplate, string? ResolvedTemplate = null)
{
    /// <summary>The template to use on this machine (override applied by the server).</summary>
    [JsonIgnore]
    public string EffectiveTemplate => string.IsNullOrWhiteSpace(ResolvedTemplate) ? PathTemplate : ResolvedTemplate!;
}

public sealed record RetentionPolicy(
    int KeepNewest = 5,
    int? CheckpointKeepHours = 48,
    int? SessionKeepAllDays = 14,
    int? SessionDailyDays = 90,
    int? SessionWeeklyDays = 365,
    int? MaxVersions = null);

public sealed record Game
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public List<GameRoot> Roots { get; init; } = new();
    public List<string> ExeNames { get; init; } = new();
    public List<string> Excludes { get; init; } = new();
    /// <summary>Only files matching one of these globs are synced; empty means all.</summary>
    public List<string> Includes { get; init; } = new();
    public string SyncMode { get; init; } = SyncModes.Auto;
    public RetentionPolicy? Retention { get; init; }
    public string? HeadVersionId { get; init; }

    /// <summary>Set for games that belong to a collection.</summary>
    public string? CollectionId { get; init; }
    public string? CollectionFolder { get; init; }

    /// <summary>Files larger than this (bytes) are skipped; null means no limit.</summary>
    public long? MaxFileSize { get; init; }

    public DateTimeOffset? DeletedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Machine ids this game syncs on, or null for all machines.</summary>
    public List<string>? SyncMachines { get; init; }

    /// <summary>Whether this game syncs on the calling machine. Defaults to true for
    /// servers that predate per-machine selection.</summary>
    public bool SyncEnabled { get; init; } = true;

    [JsonIgnore]
    public bool IsAuto => SyncMode == SyncModes.Auto;
}

/// <summary>Body for POST /games and PATCH /games/{id}.</summary>
public sealed record GameInput
{
    public string? Name { get; init; }
    public List<RootInput>? Roots { get; init; }
    public List<string>? ExeNames { get; init; }
    public List<string>? Excludes { get; init; }
    public List<string>? Includes { get; init; }
    public string? SyncMode { get; init; }
}

/// <summary>A folder whose subfolders are each a game (e.g. one folder per ROM).</summary>
public sealed record Collection
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string RootTemplate { get; init; } = "";
    public List<string> Includes { get; init; } = new();
    public List<string> Excludes { get; init; } = new();
    public List<string> ExeNames { get; init; } = new();
    public string SyncMode { get; init; } = SyncModes.Auto;
    public List<string>? SyncMachines { get; init; }
    public bool SyncEnabled { get; init; } = true;
    public int GameCount { get; init; }
    public long? MaxFileSize { get; init; }
}

/// <summary>Body for POST /collections and PATCH /collections/{id}.</summary>
public sealed record CollectionInput
{
    public string? Name { get; init; }
    public string? RootTemplate { get; init; }
    public List<string>? Includes { get; init; }
    public List<string>? Excludes { get; init; }
    public List<string>? ExeNames { get; init; }
    public string? SyncMode { get; init; }
}

public sealed record SkippedFileDto(string Path, long Size, string Reason = "too_large");

public sealed record RootInput(string Alias, string PathTemplate);

public sealed record HeadInfo(string VersionId, DateTimeOffset CreatedAt, string? MachineId);

public sealed record FileEntryDto(string Path, string Hash, long Size, DateTimeOffset Mtime);

public sealed record VersionInfo
{
    public string Id { get; init; } = "";
    public string GameId { get; init; } = "";
    public string? ParentVersionId { get; init; }
    public string? SourceVersionId { get; init; }
    public string Type { get; init; } = "";
    public string? MachineId { get; init; }
    public string? MachineName { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ClientCreatedAt { get; init; }
    public int FileCount { get; init; }
    public long TotalSize { get; init; }
    public DateTimeOffset? LatestMtime { get; init; }
    public List<string> Tags { get; init; } = new();
    /// <summary>Files the uploading machine left out (e.g. over the size limit).</summary>
    public List<SkippedFileDto> Skipped { get; init; } = new();
    public string? Note { get; init; }
    public bool Pinned { get; init; }
    public bool IsHead { get; init; }
    public bool Unchanged { get; init; }
    public List<FileEntryDto>? Files { get; init; }
}

public sealed record CreateVersionRequest(
    string? ParentVersionId,
    string Type,
    bool MakeHead,
    DateTimeOffset ClientCreatedAt,
    List<FileEntryDto> Files,
    // Left out when empty so older servers (which reject unknown fields) still accept pushes.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<SkippedFileDto>? Skipped = null);

internal sealed record ErrorEnvelope(ErrorBody? Error);

internal sealed record ErrorBody(string Code, string Message, List<string>? Missing, string? HeadVersionId);
