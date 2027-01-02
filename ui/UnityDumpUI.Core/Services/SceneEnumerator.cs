// SceneEnumerator.cs — scene walk for the Scene Explorer UI.
//
// Pure composition over BackendAdapter.CallMethodAsync +
// WalkArrayAsync; the heavy lifting lives in the callMethod RPC.
//
// All Unity engine icalls are made with `mainThread: true` (main-thread
// dispatcher) — calling them on the worker thread freezes the game on
// any non-trivial scene.
//
// Cross-Unity-version note: the FindObjects* API surface drifted three
// times across the Unity 2017 → 2022 → 6000 timeline. We probe in
// priority order (most-recent-first), fall back on the next overload
// when one isn't compiled or stripped. See the per-overload comment
// in `EnumerateGameObjectAddressesAsync`.

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UnityDumpUI.Core.Services;

public sealed class SceneEnumerator
{
    private readonly BackendAdapter _backend;
    private readonly FileLogger     _logger;

    /// <summary>What this enumerator learned about one game process.
    /// <para><c>GameObjectType</c> is the managed Type pointer of
    /// UnityEngine.GameObject, from Type.GetType.</para>
    /// <para><c>Assembly</c> is the assembly that holds UnityEngine.GameObject.
    /// Unity 5.4+ split the monolithic UnityEngine.dll into per-module DLLs
    /// (`UnityEngine.CoreModule`, `UnityEngine.PhysicsModule`, …); legacy
    /// Unity 5.3- + a few 32-bit Mono builds still ship the monolithic
    /// `UnityEngine.dll`. Downstream engine calls pass it so the assembly arg
    /// matches the runtime's loaded image list.</para>
    /// Null = not yet resolved.</summary>
    private sealed record EngineCache(int Connection, string? GameObjectType, string? Assembly);

    private EngineCache _cache = new(Connection: 0, GameObjectType: null, Assembly: null);

    // A pointer from another process must never reach this one: the DLL hands a
    // reference argument to the runtime unchecked. So what was learned over an
    // earlier connection reads as "not yet resolved".
    private EngineCache Cache
    {
        get
        {
            int connection = _backend.ConnectionId;
            EngineCache cache = _cache;
            return cache.Connection == connection ? cache : new EngineCache(connection, null, null);
        }
    }

    // Last underlying error from ResolveGameObjectTypeAsync's probe loop.
    // Surfaced in the EnumerateResult.Failure message so the user sees
    // the actual cause (e.g. "main-thread queue drain timeout") rather
    // than a generic "Type.GetType returned null".
    private string? _lastResolveError;

    private const string MscorlibAssembly             = "mscorlib";
    private const string SystemNamespace              = "System";
    private const string UnityEngineNamespace         = "UnityEngine";
    private const string UnityCoreModuleAssembly      = "UnityEngine.CoreModule";
    private const string UnityMonolithicAssembly     = "UnityEngine";
    private const string GameObjectTypeFqnCoreModule = "UnityEngine.GameObject, UnityEngine.CoreModule";
    private const string GameObjectTypeFqnMonolithic = "UnityEngine.GameObject, UnityEngine";

    /// <summary>The assembly that holds UnityEngine.GameObject in the connected game.
    /// Falls back to CoreModule before <see cref="ResolveGameObjectTypeAsync"/>
    /// has run — keeps tests + first-time callers on the historical default.</summary>
    public string UnityEngineAssembly =>
        Cache.Assembly ?? UnityCoreModuleAssembly;

    public SceneEnumerator(BackendAdapter backend, FileLogger logger)
    {
        _backend = backend;
        _logger  = logger;
    }

    /// <summary>To append to the advice to set the flag: that alone does not wake a game that
    /// has stopped.</summary>
    internal const string AlreadyPausedHint =
        "A game that is already paused goes on once its window is clicked, or when \"Keep the game "
        + "running when unfocused\" in the Teleport tab is switched on.";

    /// <summary>What to do about a call that the paused game never took from the main-thread
    /// queue, as a sentence to append; null for any other error.</summary>
    internal static string? FocusHint(string? error) =>
        error is not null && error.Contains("main-thread queue drain timeout", StringComparison.Ordinal)
            ? " The main-thread dispatcher timed out — usually this means the game "
                + "window isn't focused. Unity's `Application.runInBackground = false` "
                + "default pauses Update() when the window loses focus, which prevents "
                + "the dispatcher hook from draining the queue. Try focusing the game "
                + "window briefly, then re-clicking Search."
            : null;

    /// <summary>
    /// Returns the first <paramref name="limit"/> live <c>UnityEngine.GameObject</c>
    /// instances in the active scene as raw "0x..." addresses, in
    /// engine enumeration order. Names are NOT decoded — caller batches
    /// name fetches via <see cref="GetNameAsync"/> based on what the
    /// UI actually displays. <paramref name="limit"/> caps at 4096 (the
    /// DLL's walkArray hard cap).
    /// </summary>
    public async Task<EnumerateResult> EnumerateGameObjectAddressesAsync(
        int limit, CancellationToken ct = default)
    {
        if (limit <= 0)   limit = 100;
        if (limit > 4096) limit = 4096;

        string? typeAddr = await ResolveGameObjectTypeAsync(ct).ConfigureAwait(false);
        if (typeAddr is null)
        {
            // Hint specialization — the most common real cause is the
            // main-thread dispatcher timing out because the
            // game window isn't focused. Unity's `Application.runInBackground`
            // defaults to `false`, so when DiscreteUI is foreground the
            // engine stops ticking → `mono_runtime_invoke` stops being
            // called → the dispatcher hook never gets a chance to drain
            // the queue → `mainThread:true` RPCs time out. Surface the
            // workaround inline so the user doesn't have to grep docs.
            string baseMsg = "Type.GetType failed for both "
                + "\"UnityEngine.GameObject, UnityEngine.CoreModule\" (Unity 5.4+ module-split) "
                + "and \"UnityEngine.GameObject, UnityEngine\" (legacy monolithic). "
                + $"Last error: {_lastResolveError ?? "<none>"}.";
            string hint = FocusHint(_lastResolveError)
                ?? " Probably mscorlib isn't loaded yet, Unity hasn't initialised its "
                    + "managed assemblies, or this target ships with a non-standard engine "
                    + "assembly name.";
            return EnumerateResult.Failure(baseMsg + hint);
        }

        // Probe order — most-recent-first. Each overload's signatureMatch
        // string is exact (NOT a substring) to avoid the close-paren trap
        // (`(System.Type)` would substring-match `(System.Type, System.Boolean)`
        // because Type is followed by a comma in the haystack, never a
        // close paren — but the needle ends with ')'. Keep the exact
        // form to be unambiguous in both directions).
        var attempts = new (string Method, string Signature, CallArgRequest[] Args, string Note)[]
        {
            // Unity 2022+ replacement. The 3-arg overload is the compiled
            // one; generic FindObjectsByType<T>(...) overloads exist but
            // their JIT address is 0x0. Enums marshal as int32.
            (
                "FindObjectsByType",
                "(System.Type, UnityEngine.FindObjectsInactive, UnityEngine.FindObjectsSortMode)",
                new[]
                {
                    CallArgFactory.Address(typeAddr),
                    CallArgFactory.Int("int32", 1),   // FindObjectsInactive.Include
                    CallArgFactory.Int("int32", 0),   // FindObjectsSortMode.None
                },
                "Unity 2022+: 3-arg ByType (Type, Include=1, None=0)"
            ),
            // Unity 2018-2021: 2-arg form survives code-stripping on shipping
            // builds. `bool` = includeInactive.
            (
                "FindObjectsOfType",
                "(System.Type, System.Boolean)",
                new[]
                {
                    CallArgFactory.Address(typeAddr),
                    CallArgFactory.Bool(true),
                },
                "Unity 2018-2021: 2-arg (Type, includeInactive=true)"
            ),
            // Unity 2018-2021 1-arg fallback. Often stripped, sometimes not.
            // Active-only; misses inactive objects.
            (
                "FindObjectsOfType",
                "(System.Type)",
                new[] { CallArgFactory.Address(typeAddr) },
                "Unity 2018-2021: 1-arg (Type) — active only"
            ),
        };

        string? arrayAddress = null;
        string  usedNote     = string.Empty;
        string  lastErr      = string.Empty;
        foreach (var attempt in attempts)
        {
            var r = await _backend.CallMethodAsync(
                UnityEngineAssembly, UnityEngineNamespace, "Object", attempt.Method,
                attempt.Args,
                signatureMatch: attempt.Signature,
                mainThread: true,
                ct: ct).ConfigureAwait(false);

            if (r.Ok && r.ReturnValue.ValueKind == JsonValueKind.String)
            {
                arrayAddress = r.ReturnValue.GetString();
                usedNote     = attempt.Note;
                _logger.Write(Constants.LogCategoryView,
                    $"SceneEnumerator: array via Object.{attempt.Method} {attempt.Signature} — {attempt.Note}");
                break;
            }
            lastErr = r.Exception ?? r.Error ?? "unknown failure";
        }

        if (string.IsNullOrEmpty(arrayAddress) || arrayAddress == "0x0000000000000000")
        {
            return EnumerateResult.Failure(
                $"All FindObjects* overloads failed (last error: {lastErr}). "
                + "Most likely IL2CPP code stripping removed every overload — "
                + "very rare; consider Phase 20-HEAP fallback if you see this.");
        }

        // walkArray is a pure memory read on the DLL side, no main-thread
        // pressure. Returns up to `limit` Il2CppObject* / MonoObject*
        // elements; for pointer-typed arrays (which `Object[]` is) the
        // address lives in the `ptr` field — `value` carries primitives
        // for non-pointer arrays. Coerce to a hex-string list.
        var arrayResult = await _backend.WalkArrayAsync(
            arrayAddress, limit: limit, ct: ct).ConfigureAwait(false);

        var elements = arrayResult.Elements ?? new List<WalkedArrayElement>();
        var addresses = new List<string>(elements.Count);
        foreach (var e in elements)
        {
            string? hex = e.Ptr;
            if (string.IsNullOrEmpty(hex)
                && e.Value is JsonElement v
                && v.ValueKind == JsonValueKind.String)
            {
                hex = v.GetString();
            }
            if (string.IsNullOrEmpty(hex) || hex == "0x0000000000000000") continue;
            addresses.Add(hex);
        }

        // Count stops at the limit; Length is what the scene holds.
        int total = (int)Math.Min(arrayResult.Length, (ulong)int.MaxValue);
        return EnumerateResult.Success(addresses, total, usedNote);
    }

    /// <summary>
    /// Dispatcher pre-flight — read dispatcher stats and return a
    /// human-readable error string if the hook is installed but the
    /// engine isn't ticking (`hook_installed=true && is_healthy=false`,
    /// the classic focus-pause case). Returns null when the dispatcher
    /// looks fine OR the diagnostic RPC itself fails (soft-fail — let
    /// the real call surface any deeper issue).
    ///
    /// <para>Callers should only invoke this when they have no other
    /// workaround in play — i.e. user hasn't dialled Focus delay or
    /// pressed Enable runInBackground yet. Both are signals that the
    /// user is intentionally handling the focus-pause, so blocking
    /// them via a pre-flight check would be obnoxious.</para>
    /// </summary>
    public async Task<string?> PreflightDispatcherCheckAsync(CancellationToken ct = default)
    {
        try
        {
            DispatcherStatsResult s =
                await _backend.GetDispatcherStatsAsync(ct).ConfigureAwait(false);
            if (s.HookInstalled && !s.IsHealthy)
            {
                return "Game's Update() loop isn't ticking — the dispatcher hook is armed "
                    + "but no engine tick has fired recently. This usually means "
                    + "Application.runInBackground = false and the game window has lost "
                    + "focus. Press \"Focus fix\" in the Scene tab: either click \"Enable "
                    + "runInBackground\" there (one-shot fix for the session), or set Focus "
                    + "delay (s) to ≥3 so you can alt-tab back to the game during the countdown. "
                    + AlreadyPausedHint;
            }
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Write(Constants.LogCategoryView,
                $"SceneEnumerator: dispatcher pre-flight RPC failed (soft): {ex.GetType().Name}: {ex.Message}");
            return null;  // Soft-fail — fall through to the real call.
        }
    }

    /// <summary>
    /// One-shot helper to toggle <c>UnityEngine.Application.runInBackground</c>
    /// on the target. The property defaults to <c>false</c> — when the user
    /// switches focus from the game window to DiscreteUI, Unity pauses
    /// <c>Update()</c>, which stops <c>mono_runtime_invoke</c> from firing,
    /// which prevents the main-thread dispatcher hook from draining its
    /// queue, which makes every <c>mainThread:true</c> RPC time out.
    /// Setting it to <c>true</c> once flips that off for the rest of the
    /// process lifetime.
    ///
    /// <para>NOTE: the call itself routes through <c>mainThread:true</c>
    /// because <c>set_runInBackground</c> is an engine icall — so the
    /// caller still needs the game window to have focus at submit time
    /// (i.e. SceneExplorerViewModel's <c>FocusDelaySeconds</c> countdown
    /// applies here too). After this returns ok, all subsequent
    /// <c>mainThread:true</c> calls work regardless of which window has
    /// focus.</para>
    ///
    /// <para>Tries the resolved Unity assembly first if we've already
    /// resolved one (via <see cref="EnumerateGameObjectAddressesAsync"/>);
    /// otherwise probes <c>UnityEngine.CoreModule</c> then monolithic
    /// <c>UnityEngine</c>, the same fallback chain.</para>
    /// </summary>
    public async Task<SetRunInBackgroundResult> SetApplicationRunInBackgroundAsync(
        bool value, CancellationToken ct = default)
    {
        // Probe assembly order: resolved-survivor first (no point retrying
        // the one that already failed), then the remaining one. If no
        // resolution has happened yet, try CoreModule → monolithic.
        var attempts = new List<string>(2);
        EngineCache known = Cache;
        if (known.Assembly is not null)
        {
            attempts.Add(known.Assembly);
            if (!string.Equals(known.Assembly,
                                UnityCoreModuleAssembly, StringComparison.Ordinal))
            {
                attempts.Add(UnityCoreModuleAssembly);
            }
            else
            {
                attempts.Add(UnityMonolithicAssembly);
            }
        }
        else
        {
            attempts.Add(UnityCoreModuleAssembly);
            attempts.Add(UnityMonolithicAssembly);
        }

        string? lastErr = null;
        bool sawMethodNotFound = false;
        foreach (string asm in attempts)
        {
            var r = await _backend.CallMethodAsync(
                asm, UnityEngineNamespace, "Application", "set_runInBackground",
                new[] { CallArgFactory.Bool(value) },
                signatureMatch: "(System.Boolean)",
                mainThread: true,
                ct: ct).ConfigureAwait(false);
            if (r.Ok)
            {
                _logger.Write(Constants.LogCategoryView,
                    $"SceneEnumerator: Application.runInBackground = {value} via {asm}");
                // Lock in the survivor so EnumerateGameObjects + GetName etc.
                // use the same assembly afterwards.
                if (known.Assembly is null) _cache = known with { Assembly = asm };
                return SetRunInBackgroundResult.Success(asm);
            }
            lastErr = r.Exception ?? r.Error ?? "unknown failure";

            // "method_not_found" means the Application class WAS resolved (a
            // class/image miss returns a different DLL error) but has no
            // set_runInBackground method. On IL2CPP the managed accessor is
            // stripped whenever the game never sets runInBackground itself —
            // e.g. R-Type Dimensions EX, where both set_/get_runInBackground
            // are absent from the whole build (verified offline via
            // metadata-cli). The call can never succeed on such a target, so
            // callers should stop offering it rather than inviting a doomed
            // retry. (Mono targets keep the setter, so this stays false there.)
            if (string.Equals(r.Error, "method_not_found", StringComparison.Ordinal))
                sawMethodNotFound = true;
        }

        _logger.Write(Constants.LogCategoryView,
            $"SceneEnumerator: set_runInBackground failed across "
            + $"[{string.Join(", ", attempts)}]. last error: {lastErr ?? "<none>"}."
            + (sawMethodNotFound ? " (setter stripped from this build — unavailable)" : string.Empty));
        return SetRunInBackgroundResult.Failure(
            lastErr ?? "no UnityEngine assembly responded",
            setterUnavailable: sawMethodNotFound);
    }

    /// <summary>
    /// Returns the <c>name</c> property of a GameObject (or any Unity
    /// Object subclass — same engine getter). Null on call failure or
    /// for a destroyed-but-still-referenced wrapper. Caller should
    /// treat null as "render &lt;no name&gt;", not throw.
    /// </summary>
    public async Task<string?> GetNameAsync(string gameObjectAddress, CancellationToken ct = default)
        => (await ReadNameAsync(gameObjectAddress, ct).ConfigureAwait(false)).Name;

    /// <summary>
    /// <see cref="GetNameAsync"/> for a caller that reads many names.
    /// <c>Refusal</c> says why the game did not take the call, which the next object would
    /// meet too, with what to do about it. It is null when only this object has no name to give.
    /// </summary>
    public async Task<(string? Name, string? Refusal)> ReadNameAsync(
        string gameObjectAddress, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(gameObjectAddress)) return (null, null);

        var r = await _backend.CallMethodAsync(
            UnityEngineAssembly, UnityEngineNamespace, "Object", "get_name",
            new List<CallArgRequest>(),
            signatureMatch: "()",
            instanceAddress: gameObjectAddress,
            mainThread: true,
            ct: ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(r.Error) && !IsAboutTheInstance(r.Error))
            return (null, $"{Refusal("get_name", r)}.{FocusHint(r.Error)}");
        if (!r.Ok || r.ReturnValue.ValueKind != JsonValueKind.String) return (null, null);
        return (r.ReturnValue.GetString(), null);
    }

    // The DLL's answer for an address whose object has been collected since it was listed.
    private static bool IsAboutTheInstance(string error) =>
        error is "instance_not_an_object" or "instance_class_mismatch";

    /// <summary>
    /// Returns the direct children of <paramref name="gameObjectAddress"/>
    /// (one level down — caller recursively expands the tree). Each
    /// child has its name pre-decoded so the UI can render immediately
    /// without a second pass.
    ///
    /// Cost: 2 + 2N icalls (get_transform + get_childCount + N × GetChild
    /// + N × get_gameObject + N × get_name). At the dispatcher's typical
    /// ~5-15 ms per call this is fine for 0-30 children but pessimistic
    /// past that — fortunately gameplay GameObjects rarely have more
    /// than that under one parent.
    /// </summary>
    /// <exception cref="InvalidOperationException">The game did not answer; the object may
    /// have children all the same.</exception>
    public async Task<IReadOnlyList<GameObjectRef>> GetChildrenAsync(
        string gameObjectAddress, CancellationToken ct = default)
    {
        (List<GameObjectRef> children, string? refusal) = await ReadChildrenAsync(gameObjectAddress, ct)
            .ConfigureAwait(false);
        return refusal is null ? children : throw new InvalidOperationException(refusal);
    }

    /// <summary>The children read until the game refused a call, and why it did.</summary>
    private async Task<(List<GameObjectRef> Children, string? Refusal)> ReadChildrenAsync(
        string gameObjectAddress, CancellationToken ct)
    {
        var children = new List<GameObjectRef>();
        if (string.IsNullOrEmpty(gameObjectAddress)) return (children, null);

        // 1. GameObject.transform (property accessor).
        var transformR = await _backend.CallMethodAsync(
            UnityEngineAssembly, UnityEngineNamespace, "GameObject", "get_transform",
            new List<CallArgRequest>(),
            signatureMatch: "()",
            instanceAddress: gameObjectAddress,
            mainThread: true,
            ct: ct).ConfigureAwait(false);
        if (Refusal("get_transform", transformR) is { } noTransform) return (children, noTransform);
        if (transformR.ReturnValue.ValueKind != JsonValueKind.String) return (children, null);
        string? transformAddr = transformR.ReturnValue.GetString();
        if (string.IsNullOrEmpty(transformAddr) || transformAddr == "0x0000000000000000")
            return (children, null);

        // 2. Transform.childCount.
        var countR = await _backend.CallMethodAsync(
            UnityEngineAssembly, UnityEngineNamespace, "Transform", "get_childCount",
            new List<CallArgRequest>(),
            signatureMatch: "()",
            instanceAddress: transformAddr,
            mainThread: true,
            ct: ct).ConfigureAwait(false);
        if (Refusal("get_childCount", countR) is { } noCount) return (children, noCount);
        if (countR.ReturnValue.ValueKind != JsonValueKind.Number) return (children, null);
        int childCount = countR.ReturnValue.GetInt32();

        // 3. Loop GetChild(i) → child Transform → its GameObject → name.
        for (int i = 0; i < childCount; ++i)
        {
            ct.ThrowIfCancellationRequested();

            var childTrR = await _backend.CallMethodAsync(
                UnityEngineAssembly, UnityEngineNamespace, "Transform", "GetChild",
                new[] { CallArgFactory.Int("int32", i) },
                signatureMatch: "(System.Int32)",
                instanceAddress: transformAddr,
                mainThread: true,
                ct: ct).ConfigureAwait(false);
            // An exception is about this child, which can be gone by now; an error is not.
            if (!string.IsNullOrEmpty(childTrR.Error)) return (children, Refusal("GetChild", childTrR));
            if (!childTrR.Ok || childTrR.ReturnValue.ValueKind != JsonValueKind.String) continue;
            string? childTrAddr = childTrR.ReturnValue.GetString();
            if (string.IsNullOrEmpty(childTrAddr) || childTrAddr == "0x0000000000000000") continue;

            // Component.gameObject (the inverse of GameObject.transform).
            var childGoR = await _backend.CallMethodAsync(
                UnityEngineAssembly, UnityEngineNamespace, "Component", "get_gameObject",
                new List<CallArgRequest>(),
                signatureMatch: "()",
                instanceAddress: childTrAddr,
                mainThread: true,
                ct: ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(childGoR.Error)) return (children, Refusal("get_gameObject", childGoR));
            if (!childGoR.Ok || childGoR.ReturnValue.ValueKind != JsonValueKind.String) continue;
            string? childGoAddr = childGoR.ReturnValue.GetString();
            if (string.IsNullOrEmpty(childGoAddr) || childGoAddr == "0x0000000000000000") continue;

            string name = await GetNameAsync(childGoAddr, ct).ConfigureAwait(false) ?? string.Empty;
            children.Add(new GameObjectRef(childGoAddr, name, childCount: null));
        }
        return (children, null);
    }

    private static string? Refusal(string method, CallMethodResult r)
        => r.Ok && string.IsNullOrEmpty(r.Error) ? null : $"{method}: {r.Error ?? r.Exception ?? "failed"}";

    /// <summary>
    /// Build the "related objects" list for an inspected instance: its
    /// GameObject, the parent GameObject, and the direct child GameObjects —
    /// each a live address the Inspector can jump to. Given a Component /
    /// MonoBehaviour the GameObject is resolved via Component.get_gameObject;
    /// given a GameObject it's used directly. (Sibling components are a v2
    /// follow-up — they need GameObject.GetComponents(Type) array marshaling.)
    /// </summary>
    public async Task<RelatedObjectsResult> GetRelatedObjectsAsync(
        string instanceAddress, string instanceClass, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(instanceAddress))
            return new RelatedObjectsResult { Error = "No instance selected." };

        // Resolve the engine assembly (modular CoreModule vs monolithic
        // UnityEngine) so every downstream Object / Component / Transform call
        // targets the image the runtime actually loaded.
        string? goType = await ResolveGameObjectTypeAsync(ct).ConfigureAwait(false);
        if (goType is null)
            return new RelatedObjectsResult { Error = _lastResolveError ?? "Unity engine types not reachable." };

        string asm = UnityEngineAssembly;
        var objects = new List<RelatedObject>();

        // 1. The GameObject this instance lives on.
        string? go = string.Equals(instanceClass, "GameObject", StringComparison.Ordinal)
            ? instanceAddress
            : await CallRefAsync("Component", "get_gameObject", instanceAddress, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(go))
            return new RelatedObjectsResult
            {
                Error = "Couldn't resolve a GameObject — this instance isn't a scene Component / GameObject.",
            };

        string goName = await GetNameAsync(go, ct).ConfigureAwait(false) ?? string.Empty;
        objects.Add(GameObjectRow(RelatedKind.GameObject, goName, go, asm));

        // 2. Parent GameObject (transform.parent -> gameObject). `go` is a GameObject, so the
        // accessor is GameObject's: the DLL refuses a Component method on it.
        string? tr = await CallRefAsync("GameObject", "get_transform", go, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(tr))
        {
            string? parentTr = await CallRefAsync("Transform", "get_parent", tr, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(parentTr))
            {
                string? parentGo = await CallRefAsync("Component", "get_gameObject", parentTr, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(parentGo))
                {
                    string pn = await GetNameAsync(parentGo, ct).ConfigureAwait(false) ?? string.Empty;
                    objects.Add(GameObjectRow(RelatedKind.Parent, pn, parentGo, asm));
                }
            }
        }

        // 3. Direct children (reuse the Scene tree walk).
        (List<GameObjectRef> children, string? refusal) = await ReadChildrenAsync(go, ct).ConfigureAwait(false);
        foreach (GameObjectRef child in children)
            objects.Add(GameObjectRow(RelatedKind.Child, child.Name, child.Address, asm));

        return new RelatedObjectsResult
        {
            Objects = objects,
            Note    = refusal is null ? null : $"not every child was read ({refusal})",
        };
    }

    private RelatedObject GameObjectRow(RelatedKind kind, string name, string address, string asm) => new()
    {
        Kind      = kind,
        Label     = string.IsNullOrEmpty(name) ? "GameObject" : name,
        Address   = address,
        Assembly  = asm,
        Namespace = UnityEngineNamespace,
        Class     = "GameObject",
    };

    // Invoke a no-arg reference-returning engine accessor; null on failure / a
    // managed-null (all-zero) return.
    private async Task<string?> CallRefAsync(string cls, string method, string instance, CancellationToken ct)
    {
        var r = await _backend.CallMethodAsync(
            UnityEngineAssembly, UnityEngineNamespace, cls, method,
            new List<CallArgRequest>(), signatureMatch: "()",
            instanceAddress: instance, mainThread: true, ct: ct).ConfigureAwait(false);
        if (!r.Ok || r.ReturnValue.ValueKind != JsonValueKind.String) return null;
        string? a = r.ReturnValue.GetString();
        return string.IsNullOrEmpty(a) || a == "0x0000000000000000" ? null : a;
    }

    /// <summary>
    /// Resolve and cache the managed <c>Type</c> instance pointer for
    /// <c>UnityEngine.GameObject</c>. First call goes over the wire to
    /// <c>System.Type.GetType(string)</c>; subsequent calls return the
    /// cached address (Type instances are GC-rooted for the process
    /// lifetime once created) for as long as the connection lasts.
    ///
    /// <para>Probes the module-split FQN
    /// <c>"UnityEngine.GameObject, UnityEngine.CoreModule"</c> (Unity 5.4+)
    /// first, then falls back to the monolithic
    /// <c>"UnityEngine.GameObject, UnityEngine"</c> (Unity 5.3- + a few
    /// 32-bit Mono ports). Remembers which assembly form worked in
    /// <see cref="UnityEngineAssembly"/> so every downstream
    /// Object / GameObject / Transform / Component call passes the
    /// matching assembly arg to the DLL's <c>mono_class_from_name</c>
    /// lookup.</para>
    /// </summary>
    private async Task<string?> ResolveGameObjectTypeAsync(CancellationToken ct)
    {
        EngineCache known = Cache;
        if (known.GameObjectType is not null) return known.GameObjectType;

        // Probe order — modern module-split first (matches every Unity 5.4+
        // build we've seen), then legacy monolithic for older targets and
        // certain 32-bit Mono ports where CoreModule isn't a separate
        // managed assembly. Each tuple pairs the FQN string passed to
        // Type.GetType with the assembly NAME we'll thread through every
        // downstream CallMethodAsync. The DLL's findImage step uses the
        // assembly name (not the Type.GetType FQN string), so the pair has
        // to be consistent — using "UnityEngine.CoreModule" downstream
        // when the runtime only loaded "UnityEngine.dll" would surface as
        // "image not found" at the next call.
        var probes = new (string Fqn, string Assembly)[]
        {
            (GameObjectTypeFqnCoreModule, UnityCoreModuleAssembly),
            (GameObjectTypeFqnMonolithic, UnityMonolithicAssembly),
        };

        string? lastErr = null;
        foreach (var probe in probes)
        {
            var r = await _backend.CallMethodAsync(
                MscorlibAssembly, SystemNamespace, "Type", "GetType",
                new[] { CallArgFactory.String(probe.Fqn) },
                signatureMatch: "(System.String)",
                mainThread: true,
                ct: ct).ConfigureAwait(false);
            if (!r.Ok)
            {
                lastErr = r.Exception ?? r.Error ?? "unknown failure";
                continue;
            }
            if (r.ReturnValue.ValueKind != JsonValueKind.String) continue;
            string? addr = r.ReturnValue.GetString();
            if (string.IsNullOrEmpty(addr) || addr == "0x0000000000000000") continue;

            _cache = known with { GameObjectType = addr, Assembly = probe.Assembly };
            _logger.Write(Constants.LogCategoryView,
                $"SceneEnumerator: resolved GameObject Type via \"{probe.Fqn}\" "
                + $"(downstream assembly = {probe.Assembly})");
            return addr;
        }

        _lastResolveError = lastErr;
        _logger.Write(Constants.LogCategoryView,
            $"SceneEnumerator: GameObject Type resolution failed across "
            + $"[CoreModule, monolithic]. last error: {lastErr ?? "<none>"}.");
        return null;
    }
}

/// <summary>One row in a Scene Explorer enumeration.</summary>
public sealed class GameObjectRef
{
    public GameObjectRef(string address, string name, int? childCount)
    {
        Address    = address;
        Name       = name;
        ChildCount = childCount;
    }

    public string Address    { get; }
    public string Name       { get; }
    /// <summary>Number of direct children. Null when not yet probed
    /// (the cheap enumeration path doesn't decode this).</summary>
    public int?   ChildCount { get; }
}

/// <summary>Relationship of a related object to the inspected instance.</summary>
public enum RelatedKind { GameObject, Parent, Child, Component }

/// <summary>One related object the Inspector can jump to (re-inspect).</summary>
public sealed class RelatedObject
{
    public required RelatedKind Kind      { get; init; }
    public required string      Label     { get; init; }
    public required string      Address   { get; init; }
    public required string      Assembly  { get; init; }
    public required string      Namespace { get; init; }
    public required string      Class     { get; init; }

    public string KindLabel    => Kind.ToString();
    public string ClassDisplay => string.IsNullOrEmpty(Namespace) ? Class : $"{Namespace}.{Class}";
}

/// <summary>Result of <see cref="SceneEnumerator.GetRelatedObjectsAsync"/>.</summary>
public sealed class RelatedObjectsResult
{
    public IReadOnlyList<RelatedObject> Objects { get; init; } = Array.Empty<RelatedObject>();
    public string? Error { get; init; }
    /// <summary>What <see cref="Objects"/> lacks, or null when it is whole.</summary>
    public string? Note  { get; init; }
}

/// <summary>Result envelope from
/// <see cref="SceneEnumerator.EnumerateGameObjectAddressesAsync"/>.
/// Either <see cref="Addresses"/> is populated or <see cref="Error"/> is.</summary>
public sealed class EnumerateResult
{
    public IReadOnlyList<string> Addresses { get; }
    public int                   TotalInScene { get; }
    public string                UsedApiNote { get; }
    public string?               Error { get; }

    private EnumerateResult(IReadOnlyList<string> addrs, int total, string note, string? error)
    {
        Addresses     = addrs;
        TotalInScene  = total;
        UsedApiNote   = note;
        Error         = error;
    }

    public bool Ok => Error is null;

    internal static EnumerateResult Success(IReadOnlyList<string> addrs, int total, string note)
        => new(addrs, total, note, null);

    internal static EnumerateResult Failure(string error)
        => new(Array.Empty<string>(), 0, string.Empty, error);
}

/// <summary>Result envelope from
/// <see cref="SceneEnumerator.SetApplicationRunInBackgroundAsync"/>.
/// Either <see cref="ResolvedAssembly"/> is populated (success) or
/// <see cref="Error"/> is.</summary>
public sealed class SetRunInBackgroundResult
{
    public string? ResolvedAssembly { get; }
    public string? Error            { get; }

    /// <summary>True when the failure was <c>method_not_found</c> — i.e. the
    /// target's <c>UnityEngine.Application</c> has no <c>set_runInBackground</c>
    /// (IL2CPP stripped the managed accessor because the game never sets it).
    /// The call can never succeed on this build, so UI should surface the
    /// <see cref="SetterStrippedHint"/> workaround and stop offering the
    /// button rather than inviting another doomed retry.</summary>
    public bool SetterUnavailable { get; }

    private SetRunInBackgroundResult(string? asm, string? error, bool setterUnavailable)
    {
        ResolvedAssembly  = asm;
        Error             = error;
        SetterUnavailable = setterUnavailable;
    }

    public bool Ok => Error is null;

    /// <summary>Shared, target-agnostic guidance shown when the managed
    /// <c>Application.set_runInBackground</c> is stripped from the build so it
    /// can't be toggled via a managed call. Surfaced by both the connection-bar
    /// banner and the Scene tab button so the two stay in sync.</summary>
    public const string SetterStrippedHint =
        "This game's build stripped Application.runInBackground (IL2CPP code "
        + "stripping), so it can't be toggled from here. Keep the game window "
        + "focused, or set Focus delay (s) and alt-tab back to the game during "
        + "the countdown.";

    internal static SetRunInBackgroundResult Success(string asm) => new(asm, null, false);
    internal static SetRunInBackgroundResult Failure(string err, bool setterUnavailable = false)
        => new(null, err, setterUnavailable);
}
