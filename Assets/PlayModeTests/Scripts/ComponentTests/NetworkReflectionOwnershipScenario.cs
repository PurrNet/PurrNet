using System;
using System.Collections.Generic;
using System.Reflection;
using Cysharp.Threading.Tasks;
using PurrNet;
using PurrNet.Modules;
using UnityEngine;

/// <summary>
/// A Network Reflection method that requires ownership runs for the owner only. The server checks it too,
/// so a client that leaves its own check out gets nowhere. The other methods stay open to every player.
/// </summary>
public class NetworkReflectionOwnershipScenario : Scenario
{
    [SerializeField] private float _spawnTimeoutSeconds = 15f;
    [SerializeField] private float _callTimeoutSeconds = 15f;
    [SerializeField] private float _settleSeconds = 0.75f;
    [SerializeField] private float _despawnTimeoutSeconds = 30f;
    [SerializeField] private float _barrierTimeoutSeconds = 60f;

    private const int BarrierStart = 10450;
    private const int BarrierSpawned = 10451;
    private const int BarrierRefused = 10452;
    private const int BarrierOwned = 10453;
    private const int BarrierCalled = 10454;
    private const int BarrierEnd = 10455;

    private const int OwnerOnlyIndex = 1;
    private const int OwnerOnlyForAllIndex = 2;
    private const string RefusedError = "without ownership";

    private NetworkReflectionOwnershipRoot _prefab;

    public override void Setup(ScenarioContext ctx, NetworkManager manager)
    {
        var go = new GameObject(nameof(NetworkReflectionOwnershipRoot));
        go.SetActive(false);
        _prefab = go.AddComponent<NetworkReflectionOwnershipRoot>();

        var reflection = go.AddComponent<NetworkReflection>();
        reflection.trackedFields = new List<ReflectionData>();
        reflection.trackedMethods = new List<ReflectionMethodData>
        {
            new ReflectionMethodData
            {
                name = nameof(NetworkReflectionOwnershipRoot.Open),
                rpcType = ReflectionRPCType.ServerRpc
            },
            new ReflectionMethodData
            {
                name = nameof(NetworkReflectionOwnershipRoot.OwnerOnly),
                rpcType = ReflectionRPCType.ServerRpc,
                requireOwnership = true
            },
            new ReflectionMethodData
            {
                name = nameof(NetworkReflectionOwnershipRoot.OwnerOnlyForAll),
                rpcType = ReflectionRPCType.ObserversRpc,
                requireOwnership = true
            }
        };

        var behaviour = typeof(NetworkReflection).GetField("_trackedBehaviour",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (behaviour == null)
            throw new MissingFieldException(typeof(NetworkReflection).FullName, "_trackedBehaviour");
        behaviour.SetValue(reflection, _prefab);

        NetworkReflectionOwnershipRoot.localInstance = null;
        manager.prefabProvider.AddRuntimePrefab(_prefab.name, go);
    }

    public override async UniTask<ScenarioResult> RunScenario(ScenarioContext ctx)
    {
        VisibilityScenarioUtils.BeginErrorCapture(RefusedError);

        ScenarioResult result = default;
        try
        {
            result = await Run(ctx);
        }
        finally
        {
            result = VisibilityScenarioUtils.EndErrorCapture(result);
        }

        return result;
    }

    private async UniTask<ScenarioResult> Run(ScenarioContext ctx)
    {
        var failures = new List<string>();

        await ScenarioBarrier.Wait(ctx, BarrierStart, _barrierTimeoutSeconds);

        if (ctx.isServer)
        {
            HierarchyV2.SupressAutoOwner();
            try { Instantiate(_prefab); }
            finally { HierarchyV2.ResumeAutoOwner(); }
        }

        if (!await WaitFor(ctx, () => NetworkReflectionOwnershipRoot.localInstance, _spawnTimeoutSeconds))
            return ScenarioResult.Fail("object never spawned");

        await ScenarioBarrier.Wait(ctx, BarrierSpawned, _barrierTimeoutSeconds);

        var root = NetworkReflectionOwnershipRoot.localInstance;
        var reflection = root.GetComponent<NetworkReflection>();
        bool isRemoteClient = ctx.role == NetworkRole.Client;
        var clients = ctx.isServer ? VisibilityScenarioUtils.PickClients(ctx) : null;

        if (clients != null && clients.Count == 0)
            return ScenarioResult.Fail("need at least 1 remote client");

        if (isRemoteClient)
        {
            Call(reflection, nameof(root.OwnerOnly));

            if (!VisibilityScenarioUtils.sawExpectedError)
                failures.Add("a client was not told that the method needs ownership");

            Call(reflection, nameof(root.OwnerOnlyForAll));

            // what a client without the check above would send
            SendWithoutCheck(reflection, "MethodForwardToServer", OwnerOnlyIndex);
            SendWithoutCheck(reflection, "MethodForwardToServerThenBroadcast", OwnerOnlyForAllIndex);

            // last, so that the server has handled the refused ones once this one arrived
            Call(reflection, nameof(root.Open));
        }

        if (clients != null && !await WaitFor(ctx, () => root.openCalls >= clients.Count, _callTimeoutSeconds))
            failures.Add($"the open method ran {root.openCalls} time(s), expected {clients.Count}");

        await UniTask.WaitForSeconds(_settleSeconds, cancellationToken: ctx.cancellationToken);
        ExpectOwnerOnlyCalls(failures, root, 0, 0, "without an owner");
        await ScenarioBarrier.Wait(ctx, BarrierRefused, _barrierTimeoutSeconds);

        if (clients != null)
            reflection.GiveOwnership(clients[0]);

        if (!await WaitFor(ctx, () => reflection.owner.HasValue, _callTimeoutSeconds))
            failures.Add("the new owner never arrived");
        await ScenarioBarrier.Wait(ctx, BarrierOwned, _barrierTimeoutSeconds);

        if (isRemoteClient && reflection.isOwner)
        {
            Call(reflection, nameof(root.OwnerOnly));
            Call(reflection, nameof(root.OwnerOnlyForAll));
        }

        int expectedCalls = ctx.isServer ? 1 : 0;
        await WaitFor(ctx, () => root.ownerOnlyCalls >= expectedCalls && root.ownerOnlyBroadcasts >= 1,
            _callTimeoutSeconds);
        ExpectOwnerOnlyCalls(failures, root, expectedCalls, 1, "called by the owner");
        await ScenarioBarrier.Wait(ctx, BarrierCalled, _barrierTimeoutSeconds);

        if (ctx.isServer)
            Destroy(root.gameObject);

        if (!await WaitFor(ctx, () => !NetworkReflectionOwnershipRoot.localInstance, _despawnTimeoutSeconds))
            failures.Add("object never despawned");

        await ScenarioBarrier.Wait(ctx, BarrierEnd, _barrierTimeoutSeconds);

        return failures.Count == 0
            ? ScenarioResult.Ok("only the owner reached the methods that require ownership")
            : ScenarioResult.Fail(string.Join(" | ", failures));
    }

    private static void Call(NetworkReflection reflection, string method)
    {
        reflection.TryDispatchMethod(method, Array.Empty<object>());
    }

    private static void SendWithoutCheck(NetworkReflection reflection, string rpc, int methodIndex)
    {
        var method = typeof(NetworkReflection).GetMethod(rpc, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (method == null)
            throw new MissingMethodException(typeof(NetworkReflection).FullName, rpc);
        method.Invoke(reflection, new object[] { methodIndex, Array.Empty<object>(), default(RPCInfo) });
    }

    private static void ExpectOwnerOnlyCalls(List<string> failures, NetworkReflectionOwnershipRoot root,
        int calls, int broadcasts, string when)
    {
        if (root.ownerOnlyCalls != calls)
            failures.Add($"{when}: the owner's server method ran {root.ownerOnlyCalls} time(s), expected {calls}");
        if (root.ownerOnlyBroadcasts != broadcasts)
            failures.Add($"{when}: the owner's method for all ran {root.ownerOnlyBroadcasts} time(s), expected {broadcasts}");
    }

    private static async UniTask<bool> WaitFor(ScenarioContext ctx, Func<bool> condition, float timeoutSeconds)
    {
        try
        {
            await UniTaskUtils.WaitWithTimeout(condition, timeoutSeconds, ctx.cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
