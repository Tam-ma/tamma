using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Configuration of this server as a tamma-brain <b>Elsa cell</b>.
///
/// <para>Read from the <c>BrainCell</c> config section, then overridden by the env vars the
/// cell topology uses (<c>deploy/docker-compose.cells.yml</c> in tamma-brain):</para>
/// <list type="table">
///   <item><term><c>CELL_POOL</c></term><description><c>desktop</c> | <c>saas</c> — the one pool this cell serves.</description></item>
///   <item><term><c>CELL_ID</c></term><description>This cell's id (unique across both pools).</description></item>
///   <item><term><c>TAMMA_BRAIN_CELL_KEY</c></term><description>base64url HMAC-SHA256 key of this pool (≥ 32 bytes).</description></item>
///   <item><term><c>TAMMA_BRAIN_CELL_ENABLED</c></term><description>Defaults to enabled when a key or pool is configured. A configured pool requires the bridge.</description></item>
///   <item><term><c>TAMMA_BRAIN_CELL_MAX_SKEW_SECONDS</c></term><description>Signature freshness window (default 30).</description></item>
///   <item><term><c>TAMMA_BRAIN_PACK_VERSION</c></term><description>Pack version stamped on new runs (default <c>tamma-elsa@1.0.0</c>).</description></item>
///   <item><term><c>TAMMA_BRAIN_CELL_RUN_RETENTION_HOURS</c></term><description>Desktop pool: delete run data this many hours after its last update (default 46, ≥ 1). With the 30-minute sweep, data is gone within 47 hours.</description></item>
///   <item><term><c>TAMMA_BRAIN_CELL_RUN_MAX_AGE_HOURS</c></term><description>Desktop pool: delete a run this many hours after it started, even if it is still being updated (default 166, ≥ 1; gone within 167 hours with the sweep).</description></item>
///   <item><term><c>TAMMA_BRAIN_CELL_RETENTION_SWEEP_MINUTES</c></term><description>Minutes between retention sweeps (Desktop pool) and parked-run sweeps (every pool) (default 30, ≥ 1).</description></item>
///   <item><term><c>TAMMA_BRAIN_CELL_BLOCKS_PIECE</c></term><description>Desktop pool: the piece of the form <c>blocks.v1</c> that is switched on (default 0: no flow in it starts or goes on; at most what this engine has).</description></item>
///   <item><term><c>TAMMA_BRAIN_CELL_PARKED_RUN_HOURS</c></term><description>Every pool: close a run (<c>run_expired</c>, children ended too) when it has waited at a client step this many hours with no update to it or its children (default 24, ≥ 1).</description></item>
/// </list>
///
/// <para>Enabled-but-misconfigured fails closed at startup (<see cref="Validate"/>).</para>
/// </summary>
public sealed class BrainCellOptions
{
    public const string SectionName = "BrainCell";
    public const string DefaultPackVersion = "tamma-elsa@1.0.0";
    public const int DefaultMaxSkewSeconds = 30;
    public const int MinKeyBytes = 32;

    /// <summary>
    /// The privacy policy promises Tamma AI run data is deleted within 48 hours of the run's last
    /// activity. The worst case is the window plus two sweeps (the sweep that finds the run late,
    /// and one more if the run is busy then): 46 h + 2 × 30 min = 47 h, an hour of headroom.
    /// </summary>
    public const int DefaultRunRetentionHours = 46;
    /// <summary>
    /// Hard cap on a run's age, however recently it was updated. The policy promises at most
    /// 7 days (168 h); 166 h + 2 × 30 min = 167 h keeps it with headroom.
    /// </summary>
    public const int DefaultRunMaxAgeHours = 24 * 7 - 2;
    public const int MaxRunRetentionHours = 24 * 365;
    public const int DefaultRetentionSweepMinutes = 30;

    /// <summary>
    /// A run parked at a client step this long, with nothing in it updated, is closed
    /// <c>run_expired</c>. Generous: a laptop asleep overnight comes back to a live run. Below the
    /// Desktop retention window (46 h), so a Desktop run gets its typed end before it is deleted.
    /// </summary>
    public const int DefaultParkedRunHours = 24;
    public const int MaxRetentionSweepMinutes = 24 * 60;

    public bool Enabled { get; set; }
    public CellPool Pool { get; set; }
    public string CellId { get; set; } = string.Empty;

    /// <summary>Raw HMAC key material. Never logged; never serialized.</summary>
    public byte[] Key { get; set; } = Array.Empty<byte>();

    public int MaxSkewSeconds { get; set; } = DefaultMaxSkewSeconds;
    public string PackVersion { get; set; } = DefaultPackVersion;

    /// <summary>
    /// Desktop pool only: Desktop workflow instances (and their bookmarks and logs) are deleted
    /// once their run has not been updated for this many hours. See <c>DesktopCellRetentionService</c>.
    /// </summary>
    public int RunRetentionHours { get; set; } = DefaultRunRetentionHours;

    /// <summary>
    /// Desktop pool only: a run is deleted this many hours after its root was created, even if it
    /// is still being updated (a stuck instance can look fresh forever).
    /// </summary>
    public int RunMaxAgeHours { get; set; } = DefaultRunMaxAgeHours;

    /// <summary>Minutes between retention sweeps (Desktop pool) and parked-run sweeps (every pool).</summary>
    public int RetentionSweepMinutes { get; set; } = DefaultRetentionSweepMinutes;

    /// <summary>
    /// Every pool: hours a run may wait at a client step (an <c>execute</c> or a fan-in) with no
    /// update to it or its children before the cell closes it <c>run_expired</c>. See
    /// <c>BrainCellParkedRunService</c>. The cell sees only its own state: a step the client keeps
    /// open longer than this (for example, an approval prompt on the computer that nobody answers)
    /// looks parked, and the run is closed. A question the cell itself asks (<c>await_human</c>) is
    /// never closed by this deadline, and neither is a wait for a pull request's checks
    /// without a deadline. With one, the hours count from that deadline.
    /// </summary>
    public int ParkedRunHours { get; set; } = DefaultParkedRunHours;

    /// <summary>
    /// Rollout gate for Protocol v3 Brain-driven flows (Story D14-1). Default <c>false</c>:
    /// v1/v2 clients and existing workflows stay unaffected; v3-only endpoints (<c>/triggers/*</c>,
    /// <c>/workflows/intervene</c>) and preflight <c>await_human</c> on start activate only when
    /// enabled here and advertised via <see cref="BrainCellCapabilities.FullV3"/>.
    /// </summary>
    public bool EnableFullV3 { get; set; }

    /// <summary>
    /// Whether this cell may recover a missing bookmark row that has no fenced bookmark claim
    /// from a new cell (<c>TAMMA_BRAIN_CELL_RESUME_UNCLAIMED</c> / <c>BrainCell:ResumeUnclaimed</c>).
    /// Default <c>false</c> so the first rolling deploy with mixed old/new images never resumes a
    /// run an older cell may still be working on; turn on once no old cell image is running to
    /// also free runs that got stuck before claim fencing existed.
    /// </summary>
    public bool ResumeUnclaimed { get; set; }

    /// <summary>
    /// The piece of the form <c>blocks.v1</c> that is switched on (<c>TAMMA_BRAIN_CELL_BLOCKS_PIECE</c> / <c>BrainCell:BlocksPiece</c>).
    /// Default 0: every flow in the form needs more, so none is seeded and a start is refused with <c>not_built_yet</c>. Turned down
    /// again, the runs that began stay as they are until it is turned up, and can be ended.
    /// </summary>
    public int BlocksPiece { get; set; }
    /// <summary>After so long a start in the form <c>blocks.v1</c> gives up. No setting: the pause of a flow that opens rests on it.</summary>
    internal TimeSpan BlockStartWithin { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>The longest freshness window with which the form may be switched on, for the same reason.</summary>
    internal const int MostSkewSecondsWithBlocks = 30;

    /// <summary>Hides the key from accidental <c>ToString()</c> logging.</summary>
    public override string ToString() => $"BrainCellOptions(Enabled={Enabled}, Pool={Pool.ToWire()}, CellId={CellId}, EnableFullV3={EnableFullV3})";

    /// <summary>
    /// The control-plane database this host reads tenants and platform events from; null when it has none.
    /// A Brain cell's own database never holds those tables, so a cell has one only when
    /// <c>ConnectionStrings:ControlPlane</c> names it, and a Desktop cell never does. Any other host
    /// falls back to its own database when the name is not set; a blank one switches the control plane off.
    /// </summary>
    public string? ControlPlaneConnection(IConfiguration configuration, string? ownDatabase)
    {
        if (Enabled && Pool == CellPool.Desktop) return null;
        var connection = configuration.GetConnectionString("ControlPlane") ?? (Enabled ? null : ownDatabase);
        return string.IsNullOrWhiteSpace(connection) ? null : connection;
    }

    /// <summary>
    /// Builds the options from configuration. Throws <see cref="InvalidOperationException"/>
    /// when the cell is enabled but any of pool / id / key / skew / pack version is invalid.
    /// The exception text never contains the key.
    /// </summary>
    public static BrainCellOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        string? Pick(string env, string key)
        {
            var v = configuration[env];
            return string.IsNullOrWhiteSpace(v) ? section[key] : v;
        }

        var rawKey = Pick("TAMMA_BRAIN_CELL_KEY", "Key");
        if (string.IsNullOrWhiteSpace(rawKey) && configuration["BRAIN_SERVICE_KEY"] is { Length: > 0 } legacyKey)
        {
            Serilog.Log.Warning("BRAIN_SERVICE_KEY is deprecated. Configure TAMMA_BRAIN_CELL_KEY.");
            rawKey = legacyKey;
        }
        var rawEnabled = Pick("TAMMA_BRAIN_CELL_ENABLED", "Enabled");
        var enabled = string.IsNullOrWhiteSpace(rawEnabled)
            ? !string.IsNullOrWhiteSpace(rawKey) || !string.IsNullOrWhiteSpace(Pick("CELL_POOL", "Pool"))
            : ParseBool(rawEnabled);

        var options = new BrainCellOptions { Enabled = enabled };
        if (!enabled)
        {
            if (!string.IsNullOrWhiteSpace(Pick("CELL_POOL", "Pool")))
                throw new InvalidOperationException("A configured cell pool requires the BrainCell bridge.");
            return options;
        }

        var rawPool = Pick("CELL_POOL", "Pool")?.Trim();
        if (!CellPoolNames.TryParse(rawPool, out var pool))
            throw new InvalidOperationException("BrainCell is enabled but CELL_POOL is not 'desktop' or 'saas'.");
        options.Pool = pool;

        var cellId = Pick("CELL_ID", "CellId")?.Trim() ?? string.Empty;
        if (!IsValidCellId(cellId))
            throw new InvalidOperationException(
                "BrainCell is enabled but CELL_ID is missing or invalid (1-128 chars of [A-Za-z0-9-_.:]).");
        options.CellId = cellId;

        var key = DecodeBase64Url(rawKey);
        if (key is null || key.Length < MinKeyBytes)
            throw new InvalidOperationException(
                $"BrainCell is enabled but TAMMA_BRAIN_CELL_KEY is missing, not base64url, or shorter than {MinKeyBytes} bytes.");
        options.Key = key;

        var rawSkew = Pick("TAMMA_BRAIN_CELL_MAX_SKEW_SECONDS", "MaxSkewSeconds");
        if (string.IsNullOrWhiteSpace(rawSkew) && configuration["BRAIN_SIG_MAX_SKEW_MS"] is { Length: > 0 } milliseconds)
        {
            Serilog.Log.Warning("BRAIN_SIG_MAX_SKEW_MS is deprecated. Configure TAMMA_BRAIN_CELL_MAX_SKEW_SECONDS.");
            if (!int.TryParse(milliseconds, out var ms) || ms % 1000 != 0)
                throw new InvalidOperationException("BRAIN_SIG_MAX_SKEW_MS must represent whole seconds.");
            rawSkew = (ms / 1000).ToString();
        }
        if (!string.IsNullOrWhiteSpace(rawSkew))
        {
            if (!int.TryParse(rawSkew, out var skew) || skew < 1 || skew > 300)
                throw new InvalidOperationException("TAMMA_BRAIN_CELL_MAX_SKEW_SECONDS must be an integer in [1, 300].");
            options.MaxSkewSeconds = skew;
        }

        var pack = Pick("TAMMA_BRAIN_PACK_VERSION", "PackVersion")?.Trim();
        if (!string.IsNullOrEmpty(pack))
        {
            if (pack.Length > 64 || !pack.All(c => c is > ' ' and < (char)0x7f))
                throw new InvalidOperationException("TAMMA_BRAIN_PACK_VERSION must be 1-64 printable ASCII characters.");
            options.PackVersion = pack;
        }

        options.RunRetentionHours = ParseBoundedInt(
            Pick("TAMMA_BRAIN_CELL_RUN_RETENTION_HOURS", "RunRetentionHours"),
            DefaultRunRetentionHours, MaxRunRetentionHours,
            "TAMMA_BRAIN_CELL_RUN_RETENTION_HOURS (BrainCell:RunRetentionHours)");
        options.RunMaxAgeHours = ParseBoundedInt(
            Pick("TAMMA_BRAIN_CELL_RUN_MAX_AGE_HOURS", "RunMaxAgeHours"),
            DefaultRunMaxAgeHours, MaxRunRetentionHours,
            "TAMMA_BRAIN_CELL_RUN_MAX_AGE_HOURS (BrainCell:RunMaxAgeHours)");
        options.RetentionSweepMinutes = ParseBoundedInt(
            Pick("TAMMA_BRAIN_CELL_RETENTION_SWEEP_MINUTES", "RetentionSweepMinutes"),
            DefaultRetentionSweepMinutes, MaxRetentionSweepMinutes,
            "TAMMA_BRAIN_CELL_RETENTION_SWEEP_MINUTES (BrainCell:RetentionSweepMinutes)");
        options.ParkedRunHours = ParseBoundedInt(
            Pick("TAMMA_BRAIN_CELL_PARKED_RUN_HOURS", "ParkedRunHours"),
            DefaultParkedRunHours, MaxRunRetentionHours,
            "TAMMA_BRAIN_CELL_PARKED_RUN_HOURS (BrainCell:ParkedRunHours)");

        var rawEnableFullV3 = Pick("TAMMA_BRAIN_CELL_ENABLE_FULL_V3", "EnableFullV3");
        if (!string.IsNullOrWhiteSpace(rawEnableFullV3))
            options.EnableFullV3 = ParseBool(rawEnableFullV3, "TAMMA_BRAIN_CELL_ENABLE_FULL_V3");

        var rawResumeUnclaimed = Pick("TAMMA_BRAIN_CELL_RESUME_UNCLAIMED", "ResumeUnclaimed");
        if (!string.IsNullOrWhiteSpace(rawResumeUnclaimed))
            options.ResumeUnclaimed = ParseBool(rawResumeUnclaimed, "TAMMA_BRAIN_CELL_RESUME_UNCLAIMED");

        var rawBlocksPiece = Pick("TAMMA_BRAIN_CELL_BLOCKS_PIECE", "BlocksPiece");
        if (!string.IsNullOrWhiteSpace(rawBlocksPiece))
            options.BlocksPiece = int.TryParse(rawBlocksPiece, NumberStyles.None, CultureInfo.InvariantCulture, out var piece) && piece <= Blocks.BlockPieces.Built
                ? piece : throw new InvalidOperationException($"TAMMA_BRAIN_CELL_BLOCKS_PIECE must be a whole number from 0 to {Blocks.BlockPieces.Built}.");
        if (options.BlocksPiece > 0 && options.MaxSkewSeconds > MostSkewSecondsWithBlocks)
            throw new InvalidOperationException($"With TAMMA_BRAIN_CELL_BLOCKS_PIECE above 0, TAMMA_BRAIN_CELL_MAX_SKEW_SECONDS must be at most {MostSkewSecondsWithBlocks}.");

        return options;
    }

    private static int ParseBoundedInt(string? raw, int defaultValue, int max, string name)
    {
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        if (!int.TryParse(raw.Trim(), out var value) || value < 1 || value > max)
            throw new InvalidOperationException($"{name} must be an integer in [1, {max}].");
        return value;
    }

    /// <summary><c>tamma_brain_core::util::is_valid_id</c>.</summary>
    public static bool IsValidCellId(string? s)
        => !string.IsNullOrEmpty(s) && s.Length <= 128
           && s.All(c => c < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':'));

    private static bool ParseBool(string raw, string name = "TAMMA_BRAIN_CELL_ENABLED") => raw.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => throw new InvalidOperationException($"{name} must be true/false."),
    };

    /// <inheritdoc cref="StoreText.DecodeBase64Url"/>
    public static byte[]? DecodeBase64Url(string? raw) => StoreText.DecodeBase64Url(raw);
}
