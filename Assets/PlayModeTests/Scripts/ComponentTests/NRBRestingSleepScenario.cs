using System;
using Cysharp.Threading.Tasks;
using PurrNet;
using PurrNet.Modules;
using UnityEngine;

public class NRBRestingSleepScenario : Scenario
{
    [SerializeField] private int _cubeCount = 16;
    [SerializeField] private float _spawnTimeoutSeconds = 15f;
    [SerializeField] private float _sleepTimeoutSeconds = 10f;
    [SerializeField] private float _stayAsleepSeconds = 0.5f;
    [SerializeField] private float _despawnTimeoutSeconds = 30f;
    [SerializeField] private float _barrierTimeoutSeconds = 60f;

    private const int BarrierStart = 10420;
    private const int BarrierSpawned = 10421;
    private const int BarrierChecked = 10422;
    private const int BarrierEnd = 10423;

    private static readonly Vector3 Origin = new Vector3(4000f, 0f, 4000f);

    private NRBSleepCube _prefab;
    private GameObject _floor;

    public override void Setup(ScenarioContext ctx, NetworkManager manager)
    {
        var go = new GameObject(nameof(NRBSleepCube));
        go.SetActive(false);
        go.AddComponent<BoxCollider>();
        go.AddComponent<Rigidbody>();
        _prefab = go.AddComponent<NRBSleepCube>();
        go.AddComponent<NetworkRigidbody>();
        NRBSleepCube.spawned.Clear();
        manager.prefabProvider.AddRuntimePrefab(_prefab.name, go);
    }

    public override async UniTask<ScenarioResult> RunScenario(ScenarioContext ctx)
    {
        _floor = new GameObject("NRBSleepFloor");
        _floor.transform.position = Origin + Vector3.down * 0.5f;
        _floor.AddComponent<BoxCollider>().size = new Vector3(100f, 1f, 100f);

        try
        {
            return await Run(ctx);
        }
        finally
        {
            Destroy(_floor);
        }
    }

    private async UniTask<ScenarioResult> Run(ScenarioContext ctx)
    {
        await ScenarioBarrier.Wait(ctx, BarrierStart, _barrierTimeoutSeconds);

        if (ctx.isServer)
        {
            HierarchyV2.SupressAutoOwner();
            try
            {
                int side = Mathf.CeilToInt(Mathf.Sqrt(_cubeCount));
                for (int i = 0; i < _cubeCount; i++)
                {
                    var pos = Origin + new Vector3((i % side) * 3f, 0.5f, (i / side) * 3f);
                    Instantiate(_prefab, pos, Quaternion.identity);
                }
            }
            finally { HierarchyV2.ResumeAutoOwner(); }
        }

        try
        {
            await UniTaskUtils.WaitWithTimeout(
                () => NRBSleepCube.spawned.Count == _cubeCount,
                _spawnTimeoutSeconds, ctx.cancellationToken);
        }
        catch (TimeoutException)
        {
            return ScenarioResult.Fail($"only {NRBSleepCube.spawned.Count}/{_cubeCount} cubes spawned");
        }

        await ScenarioBarrier.Wait(ctx, BarrierSpawned, _barrierTimeoutSeconds);

        string failure = null;
        float deadline = Time.unscaledTime + _sleepTimeoutSeconds;
        float asleepSince = -1f;
        int awake = _cubeCount;
        int controlled = 0;

        while (Time.unscaledTime < deadline)
        {
            awake = 0;
            controlled = 0;
            for (int i = 0; i < NRBSleepCube.spawned.Count; i++)
            {
                var cube = NRBSleepCube.spawned[i];
                if (cube.nrb.isController)
                    controlled++;
                if (!cube.body.IsSleeping())
                    awake++;
            }

            if (awake == 0)
            {
                if (asleepSince < 0f)
                    asleepSince = Time.unscaledTime;
                else if (Time.unscaledTime - asleepSince >= _stayAsleepSeconds)
                    break;
            }
            else
            {
                asleepSince = -1f;
            }

            await UniTask.Yield(PlayerLoopTiming.Update, ctx.cancellationToken);
        }

        if (awake > 0 || asleepSince < 0f)
        {
            var sample = NRBSleepCube.spawned[0];
            failure = $"{awake}/{_cubeCount} resting cubes still awake after {_sleepTimeoutSeconds:F0}s " +
                      $"(controller of {controlled}; cube0 pos={sample.body.position} vel={NetworkRigidbodyPhysics.GetLinearVelocity(sample.body)})";
        }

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
            ? ScenarioResult.Ok($"all {_cubeCount} resting cubes asleep")
            : ScenarioResult.Fail(failure);
    }
}
