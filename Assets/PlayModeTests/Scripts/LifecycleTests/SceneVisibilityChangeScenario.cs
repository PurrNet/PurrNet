using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using PurrNet;
using PurrNet.Modules;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// The server makes a private scene public while it is loaded: every player gets the scene, and joins it
/// once, the player who was already in it too. Made private again, the scene keeps its players.
/// </summary>
public class SceneVisibilityChangeScenario : Scenario
{
    [SerializeField] private float _sceneTimeoutSeconds = 30f;
    [SerializeField] private float _settleSeconds = 0.75f;
    [SerializeField] private float _barrierTimeoutSeconds = 60f;

    private const int BarrierStart = 10470;
    private const int BarrierPrivate = 10471;
    private const int BarrierPublic = 10472;
    private const int BarrierPrivateAgain = 10473;
    private const int BarrierEnd = 10474;

    private const string SceneName = "SceneMembershipTargetA";
    private const string ScenePath = "Assets/PlayModeTests/SceneMembershipTargetA.unity";
    private const string RefusedError = "can only be called on the server";

    private static ulong _firstId;

    private readonly Dictionary<PlayerID, int> _joins = new();
    private SceneID _sceneId;

    public override void Setup(ScenarioContext ctx, NetworkManager manager) => _firstId = 0;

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
            if (ctx.isServer)
            {
                ctx.networkManager.GetModule<ScenePlayersModule>(true).onPlayerJoinedScene -= OnPlayerJoinedScene;
                if (IsSceneLoaded())
                    _ = ctx.networkManager.sceneModule.UnloadSceneAsync(SceneManager.GetSceneByName(SceneName));
            }

            result = VisibilityScenarioUtils.EndErrorCapture(result);
        }

        return result;
    }

    private async UniTask<ScenarioResult> Run(ScenarioContext ctx)
    {
        var failures = new List<string>();
        var manager = ctx.networkManager;
        int buildIndex = SceneUtility.GetBuildIndexByScenePath(ScenePath);

        if (buildIndex < 0)
            return ScenarioResult.Fail($"{SceneName} is missing from the build settings");

        await ScenarioBarrier.Wait(ctx, BarrierStart, _barrierTimeoutSeconds);

        ScenePlayersModule scenePlayers = null;
        if (ctx.isServer)
        {
            scenePlayers = manager.GetModule<ScenePlayersModule>(true);
            scenePlayers.onPlayerJoinedScene += OnPlayerJoinedScene;

            _ = manager.sceneModule.LoadSceneAsync(SceneName, new PurrSceneSettings
            {
                mode = LoadSceneMode.Additive,
                physicsMode = LocalPhysicsMode.None,
                isPublic = false
            });

            if (!await WaitFor(ctx, () => manager.sceneModule.IsSceneLoaded(buildIndex), _sceneTimeoutSeconds) ||
                !manager.sceneModule.TryGetScene(buildIndex, out _sceneId))
                return ScenarioResult.Fail("the server never loaded the private scene");

            var clients = VisibilityScenarioUtils.PickClients(ctx);
            if (clients.Count == 0)
                return ScenarioResult.Fail("need at least 1 remote client");

            scenePlayers.AddPlayerToScene(clients[0], _sceneId);
            if (!await WaitFor(ctx, () => scenePlayers.IsPlayerLoadedInScene(clients[0], _sceneId), _sceneTimeoutSeconds))
                failures.Add("the first client never loaded the private scene");

            BroadcastFirst(clients[0].id.value);
        }

        if (!await WaitFor(ctx, () => _firstId != 0, _sceneTimeoutSeconds))
            return ScenarioResult.Fail("never heard which client is in the private scene");

        bool isRemoteClient = ctx.role == NetworkRole.Client;
        bool isFirst = VisibilityScenarioUtils.IsLocalPlayer(ctx, _firstId);

        if (isRemoteClient)
        {
            if (IsSceneLoaded() != isFirst)
                failures.Add($"private: scene loaded is {IsSceneLoaded()}, expected {isFirst}");

            if (isFirst && manager.sceneModule.TryGetScene(buildIndex, out var sceneId))
            {
                manager.sceneModule.UpdateSceneVisibility(sceneId, true);
                if (!VisibilityScenarioUtils.sawExpectedError)
                    failures.Add("a client was not told that only the server changes the visibility");
            }
        }

        await ScenarioBarrier.Wait(ctx, BarrierPrivate, _barrierTimeoutSeconds);

        if (ctx.isServer)
            manager.sceneModule.UpdateSceneVisibility(_sceneId, true);

        if (!await WaitFor(ctx, IsSceneLoaded, _sceneTimeoutSeconds))
            failures.Add("public: the scene never loaded here");

        if (ctx.isServer)
        {
            if (!await WaitFor(ctx, () => CountLoaded(manager, scenePlayers) == manager.players.Count, _sceneTimeoutSeconds))
                failures.Add($"public: {CountLoaded(manager, scenePlayers)} of {manager.players.Count} players loaded the scene");
            ExpectJoinedOnce(failures, manager, "public");
        }

        await ScenarioBarrier.Wait(ctx, BarrierPublic, _barrierTimeoutSeconds);

        if (ctx.isServer)
            manager.sceneModule.UpdateSceneVisibility(_sceneId, false);

        await UniTask.WaitForSeconds(_settleSeconds, cancellationToken: ctx.cancellationToken);

        if (!IsSceneLoaded())
            failures.Add("private again: the scene was unloaded here");

        if (ctx.isServer)
        {
            if (CountLoaded(manager, scenePlayers) != manager.players.Count)
                failures.Add($"private again: {CountLoaded(manager, scenePlayers)} of {manager.players.Count} players are left");
            ExpectJoinedOnce(failures, manager, "private again");
        }

        await ScenarioBarrier.Wait(ctx, BarrierPrivateAgain, _barrierTimeoutSeconds);

        if (ctx.isServer)
            _ = manager.sceneModule.UnloadSceneAsync(SceneManager.GetSceneByName(SceneName));

        if (!await WaitFor(ctx, () => !IsSceneLoaded(), _sceneTimeoutSeconds))
            failures.Add("the scene was never unloaded");

        await ScenarioBarrier.Wait(ctx, BarrierEnd, _barrierTimeoutSeconds);

        return failures.Count == 0
            ? ScenarioResult.Ok("every player joined the scene once")
            : ScenarioResult.Fail(string.Join(" | ", failures));
    }

    private void OnPlayerJoinedScene(PlayerID player, SceneID scene, bool asServer)
    {
        if (scene != _sceneId)
            return;

        _joins.TryGetValue(player, out var count);
        _joins[player] = count + 1;
    }

    private void ExpectJoinedOnce(List<string> failures, NetworkManager manager, string phase)
    {
        for (var i = 0; i < manager.players.Count; i++)
        {
            _joins.TryGetValue(manager.players[i], out var count);
            if (count != 1)
                failures.Add($"{phase}: player {manager.players[i]} joined the scene {count} time(s), expected 1");
        }
    }

    private int CountLoaded(NetworkManager manager, ScenePlayersModule scenePlayers)
    {
        int count = 0;
        for (var i = 0; i < manager.players.Count; i++)
        {
            if (scenePlayers.IsPlayerLoadedInScene(manager.players[i], _sceneId))
                count++;
        }
        return count;
    }

    private static bool IsSceneLoaded()
    {
        var scene = SceneManager.GetSceneByName(SceneName);
        return scene.IsValid() && scene.isLoaded;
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

    [ObserversRpc(runLocally: true)]
    private static void BroadcastFirst(ulong playerId) => _firstId = playerId;
}
