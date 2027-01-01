// UserSettings.cs — JSON-persisted per-user preferences.
//
// The single home for every user-facing setting, so features don't
// sprout one settings file each.
//
// Schema is intentionally loose: every property is nullable / has a
// default so a corrupt or partial JSON falls back cleanly. AOT-safe via
// the source-gen JsonSerializerContext at the bottom of this file.

using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace UnityDumpUI.Core.Services;

/// <summary>Persisted user preferences. New keys MUST default to a
/// sensible "no opinion" value so loading an older JSON missing the key
/// behaves as if the user never set it.</summary>
public sealed class UserSettings
{
    /// <summary>Override directory for per-game snapshot DBs.
    /// <c>null</c> = use the platform default
    /// (<c>%LOCALAPPDATA%\discrete\snapshots\</c> on Windows).</summary>
    [JsonPropertyName("snapshot_db_directory")]
    public string? SnapshotDbDirectory { get; set; }

    /// <summary>Auto-save every captured snapshot to disk
    /// without an explicit click. Default <c>false</c> — user opts in
    /// via Settings dialog so wide snaps don't fill the disk unexpectedly.</summary>
    [JsonPropertyName("auto_save_snapshots")]
    public bool AutoSaveSnapshots { get; set; }

    /// <summary>Auto-prune threshold in bytes. When the
    /// per-game DB exceeds this size, the oldest snapshots are deleted
    /// until under the threshold (always preserving at least 1).
    /// Default 200 MB. <c>0</c> = pruning disabled.
    /// <para/>
    /// Rationale for 200 MB (lowered from 1 GB on 2026-05-29 after live
    /// observation): gzipped per-class blobs compress ~50× vs raw JSON.
    /// A wide 活俠傳-class snapshot that's ~100 MB in-memory lands at
    /// &lt;2 MB on disk, so 200 MB comfortably holds 100+ snapshots of
    /// the largest target before pruning kicks in.</summary>
    [JsonPropertyName("auto_prune_threshold_bytes")]
    public long AutoPruneThresholdBytes { get; set; } = DefaultAutoPruneThresholdBytes;

    public const long DefaultAutoPruneThresholdBytes = 200L * 1024 * 1024;

    // ---------- CE-export knobs (Copy CE XML / Copy CE field) -------------
    // Keys whose VM default is true / non-zero are NULLABLE so an older
    // settings.json missing them leaves the VM default intact (a plain bool
    // would deserialise to false and silently flip the toggle off). The
    // OFF-by-default collapse / flatten knobs are plain bools (absent → false
    // = the intended default).

    [JsonPropertyName("export_drilldown_depth")]        public int?  ExportDrilldownDepth        { get; set; }
    [JsonPropertyName("export_array_limit")]            public int?  ExportArrayLimit            { get; set; }
    [JsonPropertyName("export_collapse_pointer_nodes")] public bool? ExportCollapsePointerNodes  { get; set; }
    [JsonPropertyName("export_use_live_data")]          public bool? ExportUseLiveData           { get; set; }
    [JsonPropertyName("export_verbose_description")]    public bool  ExportVerboseDescription    { get; set; }
    [JsonPropertyName("export_desc_show_offset")]       public bool  ExportDescShowOffset        { get; set; }
    [JsonPropertyName("export_flatten_value_structs")]  public bool  ExportFlattenValueStructs   { get; set; }
    [JsonPropertyName("export_flatten_leaf_records")]   public bool  ExportFlattenLeafRecords    { get; set; }
    [JsonPropertyName("export_collapse_leaf_pointers")] public bool  ExportCollapseLeafPointers  { get; set; }
    [JsonPropertyName("export_collapse_chain")]         public bool  ExportCollapseChain         { get; set; }
    [JsonPropertyName("export_record_colors")]          public bool  ExportRecordColors          { get; set; }
    [JsonPropertyName("export_record_color_even")]      public string? ExportRecordColorEven     { get; set; }
    [JsonPropertyName("export_record_color_odd")]       public string? ExportRecordColorOdd      { get; set; }
    [JsonPropertyName("export_ce_xml_base_address")]    public string? ExportCeXmlBaseAddress     { get; set; }

    // Feature 1 / Feature 2 opt-ins. The enable flags are plain bools (absent →
    // false = OFF default). MinStringLength is NULLABLE so an older settings.json
    // missing it keeps the VM default (32) rather than deserialising to 0.
    [JsonPropertyName("export_enforce_min_string_length")] public bool  ExportEnforceMinStringLength { get; set; }
    [JsonPropertyName("export_min_string_length")]         public int?  ExportMinStringLength        { get; set; }
    [JsonPropertyName("export_fill_empty_array_slots")]    public bool  ExportFillEmptyArraySlots    { get; set; }
    [JsonPropertyName("export_editable_string_records")]   public bool  ExportEditableStringRecords  { get; set; }
    [JsonPropertyName("export_enum_drop_downs")]           public bool? ExportEnumDropDowns          { get; set; }
    [JsonPropertyName("export_dict_slot_labels")]          public bool  ExportDictSlotLabels         { get; set; }
    [JsonPropertyName("export_pad_array_slots")]           public bool  ExportPadArraySlots          { get; set; }
    [JsonPropertyName("export_pad_array_min_slots")]       public int?  ExportPadArrayMinSlots       { get; set; }
    [JsonPropertyName("export_pad_power_of_two")]          public bool  ExportPadToPowerOfTwo        { get; set; }
    [JsonPropertyName("export_count_records")]             public bool? ExportCountRecords           { get; set; }
    [JsonPropertyName("export_collapse_strings")]          public bool? ExportCollapseStrings        { get; set; }
    [JsonPropertyName("export_collapse_leaf_max_fields")]  public int?  ExportCollapseLeafMaxFields  { get; set; }
    [JsonPropertyName("export_find_scripts")]              public bool  ExportFindScripts            { get; set; }
    [JsonPropertyName("export_find_skip_flat_up_to")]      public int?  ExportFindSkipFlatUpTo       { get; set; }

    /// <summary>"Auto-activate" for scripts pushed into CE. Off by default: CE runs a
    /// ticked script before it answers, and an unticked one is the user's to start.</summary>
    [JsonPropertyName("push_auto_activate")] public bool PushAutoActivate { get; set; }

    /// <summary>The CE folder pushed scripts go into; null or blank =
    /// <see cref="DefaultPushFolder"/>.</summary>
    [JsonPropertyName("push_folder")] public string? PushFolder { get; set; }

    /// <summary>Pushed scripts go to the root of CE's address list instead.</summary>
    [JsonPropertyName("push_folder_off")] public bool PushFolderOff { get; set; }

    /// <summary>The folder in force; null = none.</summary>
    [JsonIgnore]
    public string? EffectivePushFolder =>
        PushFolderOff ? null : string.IsNullOrWhiteSpace(PushFolder) ? DefaultPushFolder : PushFolder.Trim();

    /// <summary>A name no table is likely to use for anything else: AOBMaker plugins
    /// before v20260930 take the first record of that name anywhere in the table.</summary>
    public const string DefaultPushFolder = "Discrete (pushed)";

    /// <summary>The "update AOBMaker" hints that were shown, space-separated, so each
    /// is shown once.</summary>
    [JsonPropertyName("aobmaker_hints_shown")] public string? AobMakerHintsShown { get; set; }

    /// <summary>Deep clone for safe mutation in the Settings dialog
    /// without affecting the active in-memory copy until the user hits
    /// Apply / OK.</summary>
    public UserSettings Clone() => new()
    {
        SnapshotDbDirectory        = SnapshotDbDirectory,
        AutoSaveSnapshots          = AutoSaveSnapshots,
        AutoPruneThresholdBytes    = AutoPruneThresholdBytes,
        ExportDrilldownDepth       = ExportDrilldownDepth,
        ExportArrayLimit           = ExportArrayLimit,
        ExportCollapsePointerNodes = ExportCollapsePointerNodes,
        ExportUseLiveData          = ExportUseLiveData,
        ExportVerboseDescription   = ExportVerboseDescription,
        ExportDescShowOffset       = ExportDescShowOffset,
        ExportFlattenValueStructs  = ExportFlattenValueStructs,
        ExportFlattenLeafRecords   = ExportFlattenLeafRecords,
        ExportCollapseLeafPointers = ExportCollapseLeafPointers,
        ExportCollapseChain        = ExportCollapseChain,
        ExportRecordColors         = ExportRecordColors,
        ExportRecordColorEven      = ExportRecordColorEven,
        ExportRecordColorOdd       = ExportRecordColorOdd,
        ExportCeXmlBaseAddress     = ExportCeXmlBaseAddress,
        ExportEnforceMinStringLength = ExportEnforceMinStringLength,
        ExportMinStringLength        = ExportMinStringLength,
        ExportFillEmptyArraySlots    = ExportFillEmptyArraySlots,
        PushAutoActivate             = PushAutoActivate,
        PushFolder                   = PushFolder,
        PushFolderOff                = PushFolderOff,
        AobMakerHintsShown           = AobMakerHintsShown,
        ExportEditableStringRecords  = ExportEditableStringRecords,
        ExportEnumDropDowns          = ExportEnumDropDowns,
        ExportDictSlotLabels         = ExportDictSlotLabels,
        ExportPadArraySlots          = ExportPadArraySlots,
        ExportPadArrayMinSlots       = ExportPadArrayMinSlots,
        ExportPadToPowerOfTwo        = ExportPadToPowerOfTwo,
        ExportCountRecords           = ExportCountRecords,
        ExportCollapseStrings        = ExportCollapseStrings,
        ExportCollapseLeafMaxFields  = ExportCollapseLeafMaxFields,
        ExportFindScripts            = ExportFindScripts,
        ExportFindSkipFlatUpTo       = ExportFindSkipFlatUpTo,
    };

    /// <summary>A copy with every setting that differs between <paramref name="before"/> and
    /// <paramref name="after"/> taken from <paramref name="after"/>.</summary>
    public UserSettings WithChanges(UserSettings before, UserSettings after)
    {
        JsonObject result = Json(this), from = Json(before), to = Json(after);
        // A null setting has no key.
        foreach (string key in from.Concat(to).Select(p => p.Key).Distinct().ToList())
        {
            if (JsonNode.DeepEquals(from[key], to[key])) continue;
            if (to[key] is { } value) result[key] = value.DeepClone();
            else                      result.Remove(key);
        }
        return result.Deserialize(UserSettingsJsonContext.Default.UserSettings)!;

        static JsonObject Json(UserSettings s) =>
            JsonSerializer.SerializeToNode(s, UserSettingsJsonContext.Default.UserSettings)!.AsObject();
    }

    /// <summary>Every setting has the same value.</summary>
    public bool SameAs(UserSettings other) =>
        JsonSerializer.Serialize(this, UserSettingsJsonContext.Default.UserSettings)
        == JsonSerializer.Serialize(other, UserSettingsJsonContext.Default.UserSettings);
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UserSettings))]
internal partial class UserSettingsJsonContext : JsonSerializerContext { }
