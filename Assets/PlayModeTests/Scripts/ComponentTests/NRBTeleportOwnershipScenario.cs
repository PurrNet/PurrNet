using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using PurrNet;
using PurrNet.Modules;
using UnityEngine;

/// <summary>
/// TeleportTo follows the network rules like any other RPC. When they require ownership, a client can't
/// teleport a body that belongs to the server, and its own copy stays where it is too. The server can
/// teleport every body, also one a client controls.
/// </summary>
public class NRBTeleportOwnershipScenario : Scenario
{
    [SerializeField] private float _spawnTimeoutSeconds = 15f;
    [SerializeField] private float _teleportTimeoutSeconds = 15f;
    [SerializeField] private float _settleSeconds = 0.75f;
    [SerializeField] private float _despawnTimeoutSeconds = 30f;
    [SerializeField] private float _barrierTimeoutSeconds = 60f;

    private const int BarrierStart = 10440;
    private const int BarrierSpawned = 10441;
    private const int BarrierRefused = 10442;
    private const int BarrierServerTeleport = 10443;
    private const int BarrierOwned = 10444;
    private const int BarrierForwardedTeleport = 10445;
    private const int BarrierOwnerTeleport = 10446;
    private const int BarrierEnd = 10447;

    private const float Tolerance = 0.1f;
    private const string RefusedError = "without ownership";

    private static readonly Vector3 Origin = new Vector3(-4000f, 50f, 4000f);
    private static readonly Vector3 RefusedSpot = Origin + new Vector3(20f, 0f, 0f);
    private static readonly Vector3 ServerSpot = Origin + new Vector3(0f, 10f, 0f);
    private static readonly Vector3 ForwardedSpot = Origin + new Vector3(0f, 20f, 0f);
    private static readonly Vector3 OwnerSpot = Origin + new Vector3(0f, 30f, 0f);

    private NRBTeleportBody _prefab;

    public override void Setup(ScenarioContext ctx, NetworkManager manager)
    {
        var go = new GameObject(nameof(NRBTeleportBody));
        go.SetActive(false);
        go.AddComponent<BoxCollider>();
        go.AddComponent<Rigidbody>().useGravity = false;
        _prefab = go.AddComponent<NRBTeleportBody>();
        go.AddComponent<NetworkRigidbody>();
        NRBTeleportBody.localInstance = null;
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
            try { Instantiate(_prefab, Origin, Quaternion.identity); }
            finally { HierarchyV2.ResumeAutoOwner(); }
        }

        if (!await WaitFor(ctx, () => NRBTeleportBody.localInstance && NRBTeleportBody.localInstance.nrb.isSpawned,
                _spawnTimeoutSeconds))
            return ScenarioResult.Fail("body never spawned");

        await ScenarioBarrier.Wait(ctx, BarrierSpawned, _barrierTimeoutSeconds);

        var body = NRBTeleportBody.localInstance;
        bool isRemoteClient = ctx.role == NetworkRole.Client;

        // The body belongs to the server and the rules require ownership: nobody may see this teleport.
        if (isRemoteClient)
        {
            body.nrb.TeleportTo(RefusedSpot);

            if (!VisibilityScenarioUtils.sawExpectedError)
                failures.Add("a client was not told that it can't teleport the server's body");
        }

        await UniTask.WaitForSeconds(_settleSeconds, cancellationToken: ctx.cancellationToken);
        ExpectAt(failures, body, Origin, "after a client's refused teleport");
        await ScenarioBarrier.Wait(ctx, BarrierRefused, _barrierTimeoutSeconds);

        if (ctx.isServer)
            body.nrb.TeleportTo(ServerSpot);

        await ExpectArrival(ctx, failures, body, ServerSpot, "after the server's teleport");
        await ScenarioBarrier.Wait(ctx, BarrierServerTeleport, _barrierTimeoutSeconds);

        if (ctx.isServer)
        {
            var clients = VisibilityScenarioUtils.PickClients(ctx);
            if (clients.Count == 0)
                return ScenarioResult.Fail("need at least 1 remote client");
            body.nrb.GiveOwnership(clients[0]);
        }

        if (!await WaitFor(ctx, () => body.nrb.owner.HasValue, _teleportTimeoutSeconds))
            failures.Add("the new owner never arrived");
        await ScenarioBarrier.Wait(ctx, BarrierOwned, _barrierTimeoutSeconds);

        // The client controls the body now, so the server has it do the teleport.
        if (ctx.isServer)
            body.nrb.TeleportTo(ForwardedSpot);

        await ExpectArrival(ctx, failures, body, ForwardedSpot, "after the server teleported a client's body");
        await ScenarioBarrier.Wait(ctx, BarrierForwardedTeleport, _barrierTimeoutSeconds);

        if (isRemoteClient && body.nrb.isOwner)
            body.nrb.TeleportTo(OwnerSpot);

        await ExpectArrival(ctx, failures, body, OwnerSpot, "after the owner's teleport");
        await ScenarioBarrier.Wait(ctx, BarrierOwnerTeleport, _barrierTimeoutSeconds);

        if (ctx.isServer)
            Destroy(body.gameObject);

        if (!await WaitFor(ctx, () => !NRBTeleportBody.localInstance, _despawnTimeoutSeconds))
            failures.Add("body never despawned");

        await ScenarioBarrier.Wait(ctx, BarrierEnd, _barrierTimeoutSeconds);

        return failures.Count == 0
            ? ScenarioResult.Ok("only the server and the owner teleported the body")
            : ScenarioResult.Fail(string.Join(" | ", failures));
    }

    private async UniTask ExpectArrival(ScenarioContext ctx, List<string> failures, NRBTeleportBody body,
        Vector3 spot, string when)
    {
        await WaitFor(ctx, () => IsAt(body, spot), _teleportTimeoutSeconds);
        ExpectAt(failures, body, spot, when);
    }

    private static void ExpectAt(List<string> failures, NRBTeleportBody body, Vector3 spot, string when)
    {
        if (!body)
            failures.Add($"{when}: the body is gone");
        else if (!IsAt(body, spot))
            failures.Add($"{when}: the body is at {body.transform.position}, expected {spot}");
    }

    private static bool IsAt(NRBTeleportBody body, Vector3 spot)
    {
        return body && Vector3.Distance(body.transform.position, spot) < Tolerance;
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
