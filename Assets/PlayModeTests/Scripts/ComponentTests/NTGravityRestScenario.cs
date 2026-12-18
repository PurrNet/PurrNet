using System;
using Cysharp.Threading.Tasks;
using PurrNet;
using PurrNet.Modules;
using UnityEngine;

public class NTGravityRestScenario : Scenario
{
    [SerializeField] private int _columns = 16;
    [SerializeField] private int _stackHeight = 3;
    [SerializeField] private int _clientFrameRate = 30;
    [SerializeField] private float _lowGravity = -1.62f;
    [SerializeField] private float _launchSpeed = 3f;
    [SerializeField] private float _lowGravitySeconds = 1.5f;
    [SerializeField] private float _spawnTimeoutSeconds = 15f;
    [SerializeField] private float _sleepTimeoutSeconds = 20f;
    [SerializeField] private float _stayAsleepSeconds = 1.5f;
    [SerializeField] private float _despawnTimeoutSeconds = 30f;
    [SerializeField] private float _barrierTimeoutSeconds = 60f;

    private const int BarrierStart = 10430;
    private const int BarrierSpawned = 10431;
    private const int BarrierSettled = 10432;
    private const int BarrierGravityRestored = 10433;
    private const int BarrierChecked = 10434;
    private const int BarrierEnd = 10435;

    private static readonly Vector3 Origin = new Vector3(-4000f, 0f, 4000f);

    private NRBSleepCube _prefab;
    private GameObject _floor;

    private int cubeCount => _columns * _stackHeight;

    public override void Setup(ScenarioContext ctx, NetworkManager manager)
    {
        var go = new GameObject("NTGravityCube");
        go.SetActive(false);
        go.AddComponent<BoxCollider>();
        go.AddComponent<Rigidbody>().interpolation = RigidbodyInterpolation.Interpolate;
        _prefab = go.AddComponent<NRBSleepCube>();
        go.AddComponent<NetworkTransform>();
        NRBSleepCube.spawned.Clear();
        manager.prefabProvider.AddRuntimePrefab(_prefab.name, go);
    }

    public override async UniTask<ScenarioResult> RunScenario(ScenarioContext ctx)
    {
        _floor = new GameObject("NTGravityFloor");
        _floor.transform.position = Origin + Vector3.down * 0.5f;
        _floor.AddComponent<BoxCollider>().size = new Vector3(100f, 1f, 100f);

        var gravity = Physics.gravity;
        int frameRate = Application.targetFrameRate;
        int vSync = QualitySettings.vSyncCount;

        try
        {
            return await Run(ctx, gravity);
        }
        finally
        {
            Physics.gravity = gravity;
            Application.targetFrameRate = frameRate;
            QualitySettings.vSyncCount = vSync;
            Destroy(_floor);
        }
    }

    private async UniTask<ScenarioResult> Run(ScenarioContext ctx, Vector3 gravity)
    {
        await ScenarioBarrier.Wait(ctx, BarrierStart, _barrierTimeoutSeconds);

        if (!ctx.isServer)
        {
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = _clientFrameRate;
        }

        if (ctx.isServer)
        {
            HierarchyV2.SupressAutoOwner();
            try
            {
                for (int c = 0; c < _columns; c++)
                {
                    for (int h = 0; h < _stackHeight; h++)
                    {
                        var pos = Origin + new Vector3((c % 4) * 1.5f, 0.5f + h, (c / 4) * 1.5f);
                        Instantiate(_prefab, pos, Quaternion.identity);
                    }
                }
            }
            finally { HierarchyV2.ResumeAutoOwner(); }
        }

        try
        {
            await UniTaskUtils.WaitWithTimeout(
                () => NRBSleepCube.spawned.Count == cubeCount,
                _spawnTimeoutSeconds, ctx.cancellationToken);
        }
        catch (TimeoutException)
        {
            return ScenarioResult.Fail($"only {NRBSleepCube.spawned.Count}/{cubeCount} cubes spawned");
        }

        await ScenarioBarrier.Wait(ctx, BarrierSpawned, _barrierTimeoutSeconds);

        string failure = await WaitForRest(ctx, "after spawn");

        await ScenarioBarrier.Wait(ctx, BarrierSettled, _barrierTimeoutSeconds);

        Physics.gravity = new Vector3(0f, _lowGravity, 0f);

        if (ctx.isServer)
        {
            for (int i = 0; i < NRBSleepCube.spawned.Count; i++)
            {
                var body = NRBSleepCube.spawned[i].body;
                body.WakeUp();
                body.AddForce(Vector3.up * _launchSpeed, ForceMode.VelocityChange);
                body.AddTorque(new Vector3(i % 3 - 1f, i % 5 - 2f, i % 7 - 3f), ForceMode.VelocityChange);
            }
        }

        await UniTask.Delay(TimeSpan.FromSeconds(_lowGravitySeconds), DelayType.Realtime,
            PlayerLoopTiming.Update, ctx.cancellationToken);

        await ScenarioBarrier.Wait(ctx, BarrierGravityRestored, _barrierTimeoutSeconds);

        Physics.gravity = gravity;

        failure ??= await WaitForRest(ctx, "after gravity change");

        await ScenarioBarrier.Wait(ctx, BarrierChecked, _barrierTimeoutSeconds);

        if (ctx.isServer)
        {
            for (int i = NRBSleepCube.spawned.Count - 1; i >= 0; i--)
                Destroy(NRBSleepCube.spawned[i].gameObject);
        }

        try
        {
            await UniTaskUtils.WaitWithTimeout(
                () => NRBSleepCube.spawned.Count == 0,
                _despawnTimeoutSeconds, ctx.cancellationToken);
        }
        catch (TimeoutException)
        {
            failure ??= $"{NRBSleepCube.spawned.Count} cubes never despawned";
        }

        await ScenarioBarrier.Wait(ctx, BarrierEnd, _barrierTimeoutSeconds);

        return failure == null
            ? ScenarioResult.Ok($"all {cubeCount} cubes stayed asleep after the gravity change")
            : ScenarioResult.Fail(failure);
    }

    private async UniTask<string> WaitForRest(ScenarioContext ctx, string phase)
    {
        float deadline = Time.unscaledTime + _sleepTimeoutSeconds;
        float asleepSince = -1f;
        int awake = cubeCount;
        int minAwake = cubeCount;

        while (Time.unscaledTime < deadline)
        {
            await UniTask.Yield(PlayerLoopTiming.EarlyUpdate, ctx.cancellationToken);
            int early = CountAwake();
            await UniTask.Yield(PlayerLoopTiming.PreLateUpdate, ctx.cancellationToken);
            awake = Mathf.Max(early, CountAwake());

            if (awake > 0)
            {
                asleepSince = -1f;
                continue;
            }

            if (asleepSince < 0f)
                asleepSince = Time.unscaledTime;
            else if (Time.unscaledTime - asleepSince >= _stayAsleepSeconds)
                return null;
        }

        for (int i = 0; i < 10; i++)
        {
            await UniTask.Yield(PlayerLoopTiming.EarlyUpdate, ctx.cancellationToken);
            minAwake = Mathf.Min(minAwake, CountAwake());
        }

        return $"{awake}/{cubeCount} cubes still awake {_sleepTimeoutSeconds:F0}s {phase} " +
               $"(min {minAwake} over the last 10 frames, isServer={ctx.isServer})";
    }

    private static int CountAwake()
    {
        int awake = 0;
        for (int i = 0; i < NRBSleepCube.spawned.Count; i++)
        {
            if (!NRBSleepCube.spawned[i].body.IsSleeping())
                awake++;
        }
        return awake;
    }
}
