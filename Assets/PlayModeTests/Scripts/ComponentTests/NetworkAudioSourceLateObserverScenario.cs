using System;
using System.Collections.Generic;
using System.Reflection;
using Cysharp.Threading.Tasks;
using PurrNet;
using PurrNet.Modules;
using UnityEngine;

/// <summary>
/// A player who starts seeing an audio source that another client controls gets its current settings.
/// Only the server learns about the new observer, so it has to ask the owner for them.
/// </summary>
public class NetworkAudioSourceLateObserverScenario : Scenario
{
    [SerializeField] private float _spawnTimeoutSeconds = 15f;
    [SerializeField] private float _syncTimeoutSeconds = 15f;
    [SerializeField] private float _despawnTimeoutSeconds = 30f;
    [SerializeField] private float _barrierTimeoutSeconds = 60f;

    private const int BarrierStart = 10460;
    private const int BarrierSpawned = 10461;
    private const int BarrierHidden = 10462;
    private const int BarrierChanged = 10463;
    private const int BarrierShown = 10464;
    private const int BarrierEnd = 10465;

    private const float OwnerPitch = 1.5f;

    private static ulong _lateId;

    private NetworkAudioSourcePlaybackRoot _prefab;

    public override void Setup(ScenarioContext ctx, NetworkManager manager)
    {
        var rootGo = new GameObject(nameof(NetworkAudioSourceLateObserverScenario));
        rootGo.SetActive(false);
        _prefab = rootGo.AddComponent<NetworkAudioSourcePlaybackRoot>();

        var audioGo = new GameObject("NetworkAudioSource");
        audioGo.transform.SetParent(rootGo.transform);

        var source = audioGo.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.volume = 0f;

        var networkAudio = audioGo.AddComponent<NetworkAudioSource>();
        var sourceField = typeof(NetworkAudioSource).GetField("_audioSource",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (sourceField == null)
            throw new MissingFieldException(typeof(NetworkAudioSource).FullName, "_audioSource");
        sourceField.SetValue(networkAudio, source);
        _prefab.networkAudio = networkAudio;

        _lateId = 0;
        manager.prefabProvider.AddRuntimePrefab(_prefab.name, rootGo);
    }

    public override async UniTask<ScenarioResult> RunScenario(ScenarioContext ctx)
    {
        VisibilityScenarioUtils.BeginErrorCapture();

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

        NetworkAudioSourcePlaybackRoot.ResetAll();
        await ScenarioBarrier.Wait(ctx, BarrierStart, _barrierTimeoutSeconds);

        NetworkAudioSourcePlaybackRoot instance = null;
        if (ctx.isServer)
        {
            HierarchyV2.SupressAutoOwner();
            try { instance = Instantiate(_prefab); }
            finally { HierarchyV2.ResumeAutoOwner(); }
        }

        if (!await WaitFor(ctx, IsAudioSpawned, _spawnTimeoutSeconds))
            return ScenarioResult.Fail("network audio source did not spawn");

        await ScenarioBarrier.Wait(ctx, BarrierSpawned, _barrierTimeoutSeconds);

        PlayerID late = default;
        if (ctx.isServer)
        {
            var clients = VisibilityScenarioUtils.PickClients(ctx);
            if (clients.Count < 2)
                return ScenarioResult.Fail($"need at least 2 remote clients, got {clients.Count}");

            late = clients[1];
            BroadcastLate(late.id.value);
            instance.networkAudio.GiveOwnership(clients[0]);
            instance.BlacklistPlayer(late);
        }

        if (!await WaitFor(ctx, () => _lateId != 0, _syncTimeoutSeconds))
            return ScenarioResult.Fail("never heard which client is hidden");

        bool isLate = VisibilityScenarioUtils.IsLocalPlayer(ctx, _lateId);
        bool hiddenOrOwned = await WaitFor(ctx,
            () => isLate ? !IsAudioSpawned() : IsAudioSpawned() && Audio().owner.HasValue, _syncTimeoutSeconds);
        if (!hiddenOrOwned)
            failures.Add(isLate ? "the audio source was not hidden" : "the audio source got no owner");

        await ScenarioBarrier.Wait(ctx, BarrierHidden, _barrierTimeoutSeconds);

        if (!isLate && IsAudioSpawned() && Audio().isOwner)
        {
            Audio().loop = true;
            Audio().pitch = OwnerPitch;
            Audio().Stop(); // sends the two settings reliably
        }

        if (!isLate && !await WaitFor(ctx, HasOwnerSettings, _syncTimeoutSeconds))
            failures.Add($"the owner's settings never arrived: {Describe()}");

        await ScenarioBarrier.Wait(ctx, BarrierChanged, _barrierTimeoutSeconds);

        if (ctx.isServer)
            instance.RemoveBlacklistPlayer(late);

        if (isLate && !await WaitFor(ctx, HasOwnerSettings, _syncTimeoutSeconds))
            failures.Add($"the late observer didn't get the owner's settings: {Describe()}");

        await ScenarioBarrier.Wait(ctx, BarrierShown, _barrierTimeoutSeconds);

        if (instance)
            instance.Despawn();

        if (!await WaitFor(ctx, () => !NetworkAudioSourcePlaybackRoot.LocalInstance, _despawnTimeoutSeconds))
            failures.Add("network audio source did not despawn");

        await ScenarioBarrier.Wait(ctx, BarrierEnd, _barrierTimeoutSeconds);

        return failures.Count == 0
            ? ScenarioResult.Ok(isLate ? "late observer got the owner's settings" : "bystander")
            : ScenarioResult.Fail(string.Join(" | ", failures));
    }

    private static NetworkAudioSource Audio() => NetworkAudioSourcePlaybackRoot.LocalInstance.networkAudio;

    private static bool IsAudioSpawned()
    {
        return NetworkAudioSourcePlaybackRoot.LocalInstance && Audio() && Audio().isSpawned;
    }

    private static bool HasOwnerSettings()
    {
        return IsAudioSpawned() && Audio().audioSource.loop && Mathf.Approximately(Audio().audioSource.pitch, OwnerPitch);
    }

    private static string Describe()
    {
        return IsAudioSpawned()
            ? $"loop={Audio().audioSource.loop}, pitch={Audio().audioSource.pitch}"
            : "not spawned";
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
    private static void BroadcastLate(ulong playerId) => _lateId = playerId;
}
