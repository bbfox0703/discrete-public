// FieldOffsetProtocolTests.cs — [ThreadStatic] field offsets.
// [ThreadStatic] fields carry THREAD_STATIC_FIELD_OFFSET = (size_t)-1 on
// IL2CPP (18446744073709551615 on x64, 4294967295 on x86). getClassInfo /
// dumpClassInfo / searchSymbols / whatIsAt / getStaticFieldData /
// findFieldReferences payloads holding one must deserialize, and PipeClient
// must wrap a JsonException as PipeProtocolException.

using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;
using Xunit;

namespace UnityDumpUI.Tests;

public class FieldOffsetProtocolTests
{
    [Fact]
    public void ClassInfo_AndWalk_CarryTheRuntimesShapeOfAFieldType()
    {
        GetClassInfoResult c = JsonSerializer.Deserialize("""
            { "namespace": "Game", "name": "Packed", "value_size": 5, "methods": [], "fields": [
              { "name": "k", "type": "UnityEngine.KeyCode", "offset": 16, "flags": 1, "static": false,
                "is_enum": true, "is_value_type": true, "underlying_type": "System.Int32", "value_size": 4 },
              { "name": "r", "type": "Game.Ref", "offset": 24, "flags": 1, "static": false } ] }
            """, ProtocolJsonContext.Default.GetClassInfoResult)!;
        Assert.Equal(5, c.ValueSize);
        FieldEntry k = c.Fields![0], r = c.Fields[1];
        Assert.True(k.IsEnum && k.IsValueType);
        Assert.Equal("System.Int32", k.UnderlyingType);
        Assert.Equal(4, k.ValueSize);
        Assert.False(r.IsEnum || r.IsValueType);
        Assert.Null(r.ValueSize);

        WalkInstanceResult w = JsonSerializer.Deserialize("""
            { "fields": [ { "name": "p", "type": "Game.Packed", "offset": 16, "is_value_type": true, "value_size": 5 } ] }
            """, ProtocolJsonContext.Default.WalkInstanceResult)!;
        Assert.Equal(5, w.Fields![0].ValueSize);
    }

    [Fact]
    public void GetClassInfo_DeserializesThreadStaticUnsignedSentinels_AsMinusOne()
    {
        const string json = """
        {
          "id": 1,
          "result": {
            "namespace": "System.Threading",
            "name": "Thread",
            "fields": [
              { "name": "s_currentThreadX64", "type": "System.Threading.Thread", "offset": 18446744073709551615, "flags": 16, "static": true },
              { "name": "s_currentThreadX86", "type": "System.Threading.Thread", "offset": 4294967295, "flags": 16, "static": true },
              { "name": "s_normalized",       "type": "System.Threading.Thread", "offset": -1, "flags": 16, "static": true },
              { "name": "_managedThreadId",   "type": "System.Int32",            "offset": 24, "flags": 1,  "static": false }
            ],
            "methods": []
          }
        }
        """;

        RpcEnvelope<GetClassInfoResult>? env = JsonSerializer.Deserialize(
            json, ProtocolJsonContext.Default.RpcEnvelopeGetClassInfoResult);

        Assert.NotNull(env?.Result?.Fields);
        Assert.Equal(4, env!.Result!.Fields!.Count);
        Assert.Equal(-1, env.Result.Fields[0].Offset);
        Assert.Equal(-1, env.Result.Fields[1].Offset);
        Assert.Equal(-1, env.Result.Fields[2].Offset);
        Assert.Equal(24, env.Result.Fields[3].Offset);
    }

    [Fact]
    public void DumpClassInfo_BatchWithThreadStaticField_DoesNotAbortEntireBatch()
    {
        const string json = """
        {
          "id": 2,
          "result": {
            "rows": [
              {
                "assembly": "mscorlib",
                "namespace": "System.Threading",
                "name": "Thread",
                "fields": [
                  { "name": "t_current", "type": "System.Threading.Thread", "offset": 18446744073709551615, "flags": 16, "static": true }
                ],
                "methods": []
              },
              {
                "assembly": "mscorlib",
                "namespace": "System",
                "name": "String",
                "fields": [
                  { "name": "_stringLength", "type": "System.Int32", "offset": 16, "flags": 1, "static": false }
                ],
                "methods": []
              }
            ],
            "count": 2,
            "scanned_classes": 2,
            "truncated": false
          }
        }
        """;

        RpcEnvelope<DumpClassInfoResult>? env = JsonSerializer.Deserialize(
            json, ProtocolJsonContext.Default.RpcEnvelopeDumpClassInfoResult);

        Assert.NotNull(env?.Result?.Rows);
        Assert.Equal(2, env!.Result!.Rows.Count);
        Assert.Equal(-1, env.Result.Rows[0].Fields![0].Offset);
        Assert.Equal(16, env.Result.Rows[1].Fields![0].Offset);
    }

    [Fact]
    public void SearchSymbols_HandlesUnsignedSentinelsAndNullMethodOffset()
    {
        const string json = """
        {
          "id": 3,
          "result": {
            "matches": [
              { "namespace": "System.Threading", "class": "Thread", "assembly": "mscorlib", "name": "t_x64", "kind": "field",  "type": "System.Object", "offset": 18446744073709551615, "static": true },
              { "namespace": "System.Threading", "class": "Thread", "assembly": "mscorlib", "name": "t_x86", "kind": "field",  "type": "System.Object", "offset": 4294967295, "static": true },
              { "namespace": "System.Threading", "class": "Thread", "assembly": "mscorlib", "name": "Sleep", "kind": "method", "token": 100663297, "static": true },
              { "namespace": "System.Threading", "class": "Thread", "assembly": "mscorlib", "name": "_id",   "kind": "field",  "type": "System.Int32", "offset": 20, "static": false }
            ],
            "scanned_classes": 1,
            "truncated": false
          }
        }
        """;

        RpcEnvelope<SearchSymbolsResult>? env = JsonSerializer.Deserialize(
            json, ProtocolJsonContext.Default.RpcEnvelopeSearchSymbolsResult);

        Assert.NotNull(env?.Result?.Matches);
        Assert.Equal(4, env!.Result!.Matches.Count);
        Assert.Equal(-1, env.Result.Matches[0].Offset);
        Assert.Equal(-1, env.Result.Matches[1].Offset);
        Assert.Null(env.Result.Matches[2].Offset);
        Assert.Equal(20, env.Result.Matches[3].Offset);
    }

    [Fact]
    public void WhatIsAt_StaticFieldData_AndFieldReferences_NormalizeUnsignedSentinels()
    {
        const string whatIsAtJson = """
        {
          "id": 4,
          "result": {
            "found": true,
            "field": { "name": "t_slot", "type": "System.Int32", "offset": 18446744073709551615, "size": 4, "isStatic": true }
          }
        }
        """;
        const string staticFieldJson = """
        {
          "id": 5,
          "result": {
            "field": "t_slot",
            "type": "System.Int32",
            "offset": 18446744073709551615,
            "flags": 16,
            "address": "0x0000000000000000"
          }
        }
        """;
        const string fieldRefsJson = """
        {
          "id": 6,
          "result": {
            "ok": true,
            "field": { "name": "t_slot", "type": "System.Int32", "offset": 18446744073709551615, "isStatic": true },
            "references": []
          }
        }
        """;

        var whatIsAt = JsonSerializer.Deserialize(whatIsAtJson, ProtocolJsonContext.Default.RpcEnvelopeWhatIsAtResult);
        var staticField = JsonSerializer.Deserialize(staticFieldJson, ProtocolJsonContext.Default.RpcEnvelopeGetStaticFieldDataResult);
        var fieldRefs = JsonSerializer.Deserialize(fieldRefsJson, ProtocolJsonContext.Default.RpcEnvelopeFindFieldReferencesResult);

        Assert.Equal(-1, whatIsAt!.Result!.Field!.Offset);
        Assert.Equal(-1, staticField!.Result!.Offset);
        Assert.Equal(-1L, fieldRefs!.Result!.Field!.Offset);
    }

    [Fact]
    public async Task PipeClient_MalformedJsonResponse_ThrowsPipeProtocolException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string pipeName = $"DiscreteUITest_BadJson_{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var client = new PipeClient(pipeName);

        Task serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true) { AutoFlush = true };
            _ = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            await writer.WriteLineAsync("{not-valid-json").ConfigureAwait(false);
        }, ct);

        await client.ConnectAsync(timeoutMs: 2000, ct).ConfigureAwait(true);

        PipeProtocolException ex = await Assert.ThrowsAsync<PipeProtocolException>(
            () => client.SendAsync("ping", args: null, ProtocolJsonContext.Default.RpcEnvelopePingResult, ct));

        Assert.IsType<JsonException>(ex.InnerException);

        await serverTask.ConfigureAwait(true);
        await client.DisposeAsync().ConfigureAwait(true);
    }

    [Fact]
    public void MetadataStatsResult_DeserializesTypeTablesSupportedAndDegradedFlags()
    {
        const string supportedJson = """
        {
          "id": 7,
          "result": {
            "scope": "metadata_all",
            "total_classes": 42,
            "tablesDegraded": false,
            "typeTablesSupported": true
          }
        }
        """;
        const string stringsOnlyJson = """
        {
          "id": 8,
          "result": {
            "scope": "metadata_all",
            "total_classes": 0,
            "tablesDegraded": false,
            "typeTablesSupported": false
          }
        }
        """;
        const string legacyJson = """
        {
          "id": 9,
          "result": {
            "scope": "metadata_all",
            "total_classes": 10
          }
        }
        """;

        var supported = JsonSerializer.Deserialize(supportedJson, ProtocolJsonContext.Default.RpcEnvelopeMetadataStatsResult);
        var stringsOnly = JsonSerializer.Deserialize(stringsOnlyJson, ProtocolJsonContext.Default.RpcEnvelopeMetadataStatsResult);
        var legacy = JsonSerializer.Deserialize(legacyJson, ProtocolJsonContext.Default.RpcEnvelopeMetadataStatsResult);

        Assert.True(supported!.Result!.TypeTablesSupported);
        Assert.False(supported.Result.TablesDegraded);
        Assert.False(stringsOnly!.Result!.TypeTablesSupported);
        Assert.Null(legacy!.Result!.TypeTablesSupported);
    }

    // ─── Snapshot statics and schema ───────────────────────────────────

    // -1 from the DLL; the two unsigned sentinels from older DLLs and stored snapshots.
    private const string ThreadStaticSnapshotClassJson = """
        {
          "assembly": "Assembly-CSharp", "namespace": "Game", "name": "Pool",
          "statics": [
            { "name": "t_now",  "type": "System.Int32", "offset": -1,                   "error": "thread_static" },
            { "name": "t_x64",  "type": "System.Int32", "offset": 18446744073709551615, "error": "thread_static" },
            { "name": "t_x86",  "type": "System.Int32", "offset": 4294967295,           "error": "thread_static" },
            { "name": "s_ok",   "type": "System.Int32", "offset": 24,                   "value": 7 }
          ],
          "schema":    [ { "name": "hp", "type": "System.Int32", "offset": 16, "from": "Pool" },
                         { "name": "bad", "type": "System.Int32", "offset": -1, "from": "Pool" } ],
          "instances": [ { "address": "0x1000", "v": [ { "value": 5 }, { "value": 6 } ] } ]
        }
        """;

    private static void AssertThreadStaticOffsets(SnapshotClassEntry c)
    {
        Assert.Equal(new[] { -1, -1, -1, 24 }, c.Statics!.ConvertAll(f => f.Offset));
        Assert.Equal(new[] { 16, -1 }, c.Instances![0].Fields.ConvertAll(f => f.Offset));
    }

    [Fact]
    public void SnapshotChunk_ThreadStaticOffsets_DeserializeAsMinusOne()
    {
        string json = $$"""
            { "id": 1, "result": { "ok": true, "snapshotId": "s", "cursor": 0, "nextCursor": 1,
              "done": true, "classes": [ {{ThreadStaticSnapshotClassJson}} ] } }
            """;
        var env = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.RpcEnvelopeSnapshotChunkResult);
        SnapshotChunkResult chunk = env!.Result!;
        chunk.NormalizeDeduped();
        SnapshotClassEntry c = Assert.Single(chunk.Classes);
        AssertThreadStaticOffsets(c);

        // The stored form is the same JSON, so a second round trip must be stable.
        string stored = JsonSerializer.Serialize(c, ProtocolJsonContext.Default.SnapshotClassEntry);
        Assert.DoesNotContain("18446744073709551615", stored);
        AssertThreadStaticOffsets(JsonSerializer.Deserialize(stored, ProtocolJsonContext.Default.SnapshotClassEntry)!);
    }

    [Fact]
    public async Task SnapshotStore_RoundTripsThreadStaticOffsets()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var chunk = new SnapshotChunkResult
        {
            Classes = { JsonSerializer.Deserialize(ThreadStaticSnapshotClassJson,
                                                   ProtocolJsonContext.Default.SnapshotClassEntry)! },
        };
        chunk.NormalizeDeduped();
        string path = Path.Combine(Path.GetTempPath(), $"FieldOffsetStore_{Guid.NewGuid():N}.db");
        try
        {
            await using (var store = await SnapshotStore.OpenAsync(path, "build1", "Game.exe", ct: ct))
            {
                long id = await store.SaveSnapshotAsync(new SnapshotPersistRequest
                {
                    Label = "x", CapturedAtUtc = "2026-01-01T00:00:00Z", GameBuildId = "build1",
                    GameSessionId = "s", TargetProcess = "Game.exe", Backend = "il2cpp",
                    TotalClasses = 1, TotalInstances = 1, FieldValueCount = 6,
                    Classes = chunk.Classes,
                }, ct);
                AssertThreadStaticOffsets(Assert.Single(await store.LoadClassesAsync(id, ct)));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public void SnapshotFieldIndex_ThreadStaticShowsNoOffset()
    {
        var chunk = new SnapshotChunkResult
        {
            Classes = { JsonSerializer.Deserialize(ThreadStaticSnapshotClassJson,
                                                   ProtocolJsonContext.Default.SnapshotClassEntry)! },
        };
        chunk.NormalizeDeduped();
        var env = new UnityDumpUI.ViewModels.SnapshotEnvelope
        {
            Classes = chunk.Classes, ClassesLoaded = true,
        };
        env.BuildFieldIndex();
        Assert.Equal(-1, env.FieldIndex["Assembly-CSharp|Game.Pool|static|-1|t_x64"].FieldOffset);
        Assert.Equal(24, env.FieldIndex["Assembly-CSharp|Game.Pool|static|24|s_ok"].FieldOffset);
    }
}
