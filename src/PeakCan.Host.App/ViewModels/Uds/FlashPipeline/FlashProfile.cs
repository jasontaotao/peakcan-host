using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.HIL.Core.Uds.IsoTp;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>
/// Persisted flashing pipeline configuration: the programming-address CAN-ID pair
/// plus the ordered, toggleable <see cref="FlashStep"/> sequence. Operators edit a
/// profile in the flashing view, then Save it (via <see cref="ToJson"/>) and Load it
/// later (via <see cref="FromJson"/>) across sessions.
/// <para>
/// The programming CAN-ID pair defaults to the OEM-de-facto programming address
/// 0x714/0x760 — DISTINCT from the diagnostic pair 0x7E0/0x7E8. This is not a
/// cosmetic choice: it is the precondition for the secondary IsoTpLayer (constructed
/// at flash time per <c>PipelineExecutor</c>) to coexist with the diagnostic IsoTpLayer
/// on the shared <c>ChannelRouter</c> without response-ID clash. The IsoTpLayer filters
/// incoming frames by its <c>ResponseId</c> (ReceiveFlow.cs), so two layers with
/// different ResponseIds cleanly consume the same bus without cross-talk.
/// </para>
/// </summary>
public sealed class FlashProfile
{
    /// <summary>
    /// ISO-TP CAN-ID pair for the programming-session IsoTpLayer. Must differ
    /// from the diagnostic 0x7E0/0x7E8 pair for the coexistence invariant above.
    /// Defaults to 0x714 / 0x760.
    /// </summary>
    public CanIdConfig ProgrammingCanId { get; set; } = new()
    {
        RequestId = 0x714,
        ResponseId = 0x760,
        FunctionalId = 0x7DF, // OBD-II broadcast for 0x28
    };

    /// <summary>Human-readable name shown in the profile selector.</summary>
    public string Name { get; set; } = "Default Flash";

    /// <summary>
    /// Ordered, toggleable pipeline steps. Backed by <see cref="ObservableCollection{T}"/>
    /// so the flashing view binds add/remove/reorder. Defaults to the documented
    /// 7-step template via <see cref="CreateDefault"/>.
    /// </summary>
    public ObservableCollection<FlashStep> Steps { get; set; } = new();

    /// <summary>
    /// Phase 2: Loaded firmware files. Each file yields one or more address-contiguous
    /// segments. Download steps reference segments by index into this collection's
    /// flattened segment list.
    /// </summary>
    public ObservableCollection<FirmwareFile> FirmwareFiles { get; set; } = new();

    /// <summary>
    /// Phase 2: The single loaded flash driver. A flash driver is a small routine
    /// (DLL or binary) downloaded to ECU RAM before the main firmware, executed to
    /// perform erase/write. Single (not a collection) — an ECU has exactly one
    /// flashing routine active at a time; loading a new one replaces the previous.
    /// </summary>
    public FlashDriver? FlashDriver { get; set; }

    /// <summary>
    /// Phase 2 §3.3: Global auto-reset on failure flag. When true, the executor triggers
    /// EcuReset(0x01) on any step failure to leave the ECU in a sane state. Replaces the
    /// per-step AutoResetOnFailure column.
    /// </summary>
    public bool AutoResetOnFailure { get; set; } = true;

    // ---- Serialization ----

    // A single cached options instance keeps ToJson byte-stable across calls
    // (same options ⇒ same output order/indentation) and reuses the source-gen
    // context cache. WriteIndented gives human-editable profile files in AppData.
    // PropertyNamingPolicy left null (PascalCase) so the JSON keys match the
    // C# property names verbatim — easier to diff against the source model and
    // avoids a second round of translation when debugging from the UI.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Serialize to a human-readable, byte-stable JSON string.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>
    /// Deserialize from a JSON string produced by <see cref="ToJson"/>.
    /// </summary>
    /// <param name="json">The JSON text. Must not be null/empty.</param>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
    /// <exception cref="JsonException">The string is empty or malformed.</exception>
    public static FlashProfile FromJson(string json)
        => FromJson(json, out _);

    /// <summary>
    /// Deserialize from a JSON string produced by <see cref="ToJson"/>, additionally
    /// reporting legacy-format migrations found in the source text.
    /// <para>
    /// Task 5 removed <c>SubFunction</c> from <see cref="DtcControlParams"/>: the DTC
    /// step is now clear-only (0x14). A legacy profile's read-style step
    /// (0x19, <c>SubFunction</c> 0x01/0x02/0x03) silently loses that property on
    /// deserialize, so the caller is told the step was coerced to clear. This method
    /// never rewrites the file; re-serializing via <see cref="ToJson"/> naturally
    /// omits the now-unknown property.
    /// </para>
    /// </summary>
    /// <param name="json">The JSON text. Must not be null/empty.</param>
    /// <param name="migrationWarnings">Human-readable migration notices (empty when none).</param>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
    /// <exception cref="JsonException">The string is empty or malformed.</exception>
    public static FlashProfile FromJson(string json, out IReadOnlyList<string> migrationWarnings)
    {
        ArgumentNullException.ThrowIfNull(json);
        // JsonSerializer.Deserialize on an empty/whitespace string throws JsonException
        // ("input does not have any valid JSON"); surface it uniformly.
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new JsonException("FlashProfile JSON is empty.");
        }

        // Pre-scan the raw text: the removed SubFunction is unknown to the typed model,
        // so only JsonDocument can still see it.
        var warnings = new List<string>();
        // Phase 2 grouped SecurityAccess params postdate legacy profiles. The JsonConstructor
        // creates a default group, so without a migration the grouped-first consumers would
        // ignore a legacy profile's flat Mode/DllPath/ManualKeyHex. Remember which steps need
        // the flat → group copy after deserialization (one entry per raw step, same order).
        var legacySecurityAccessSteps = new List<bool>();
        using (var doc = JsonDocument.Parse(json))
        {
            if (doc.RootElement.TryGetProperty(nameof(Steps), out var steps) &&
                steps.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in steps.EnumerateArray())
                {
                    if (step.ValueKind != JsonValueKind.Object)
                    {
                        legacySecurityAccessSteps.Add(false);
                        continue;
                    }

                    legacySecurityAccessSteps.Add(
                        step.TryGetProperty("Kind", out var securityKind) &&
                        securityKind.ValueKind == JsonValueKind.Number &&
                        securityKind.GetInt32() == (int)FlashStepKind.SecurityAccess &&
                        !step.TryGetProperty("SecurityAccess", out _));

                    // Only DTC steps carried SubFunction; Kind is serialized numerically.
                    if (!step.TryGetProperty("Kind", out var kind) ||
                        kind.ValueKind != JsonValueKind.Number ||
                        kind.GetInt32() != (int)FlashStepKind.DtcControl)
                        continue;

                    if (step.TryGetProperty("DtcControl", out var dc) &&
                        dc.ValueKind == JsonValueKind.Object &&
                        dc.TryGetProperty("SubFunction", out var sub) &&
                        sub.ValueKind == JsonValueKind.Number &&
                        sub.GetInt32() != 0x14)
                    {
                        warnings.Add(
                            $"旧 profile 的读取型 DTC 步骤已改为清除，原 SubFunction=0x{sub.GetInt32():X2} 已忽略。");
                    }
                }
            }
        }

        var profile = JsonSerializer.Deserialize<FlashProfile>(json, JsonOptions)
                      ?? throw new JsonException("FlashProfile deserialized to null.");

        // Legacy profile without a SecurityAccess group: copy the flat fields into the group
        // created by the JsonConstructor, so preflight/factory/executor (grouped-first) see
        // the operator's actual mode/path instead of the Manual/empty default.
        if (profile.Steps is { } profileSteps)
        {
            for (int i = 0; i < profileSteps.Count && i < legacySecurityAccessSteps.Count; i++)
            {
                if (!legacySecurityAccessSteps[i]) continue;
                var step = profileSteps[i];
                if (step.Kind != FlashStepKind.SecurityAccess || step.SecurityAccess is not { } group)
                    continue;

                group.Level = step.SecurityLevel;
                group.Mode = step.SecurityMode;
                group.ManualKeyHex = step.ManualKeyHex;
                group.DllPath = step.DllPath;
                group.SeedLength = step.SeedLength;
            }
        }

        migrationWarnings = warnings;
        return profile;
    }

    /// <summary>
    /// Build the documented default 9-step template:
    /// PreCheck(off/grey) → SessionControl(on) → SecurityAccess(on, level 1, Manual)
    /// → Erase(on, 0xFF00) → DownloadTransfer(on) → Verify(off) → EcuReset(on, Hard).
    /// </summary>
    public static FlashProfile CreateDefault()
    {
        var profile = new FlashProfile
        {
            ProgrammingCanId = new CanIdConfig
            {
                RequestId = 0x714,
                ResponseId = 0x760,
                FunctionalId = 0x7DF, // OBD-II broadcast for 0x28
            },
            Name = "Default Flash",
            Steps =
            [
                // 预编程检查：刷写前检查预条件（车速=0、电压、档位等）
                new FlashStep(FlashStepKind.PreCheck),
                new FlashStep(FlashStepKind.SessionControl),
                new FlashStep(FlashStepKind.SecurityAccess),
                new FlashStep(FlashStepKind.FlashDriverDownload),
                new FlashStep(FlashStepKind.Erase),
                new FlashStep(FlashStepKind.DownloadTransfer),
                new FlashStep(FlashStepKind.Verify),
                new FlashStep(FlashStepKind.EcuReset),
                // 依赖性检查：刷写完成后检查编程完整性和软硬件兼容性
                new FlashStep(FlashStepKind.DependencyCheck),
            ],
        };
        return profile;
    }
}
