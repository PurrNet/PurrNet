using System.Collections.Generic;
using PurrNet;
using UnityEngine;

public class NRBSleepCube : NetworkIdentity
{
    public static readonly List<NRBSleepCube> spawned = new();

    public Rigidbody body { get; private set; }
    public NetworkRigidbody nrb { get; private set; }

    private void Awake()
    {
        body = GetComponent<Rigidbody>();
        nrb = GetComponent<NetworkRigidbody>();
    }

    protected override void OnEarlySpawn() => gameObject.SetActive(true);

    protected override void OnSpawned()
    {
        if (!spawned.Contains(this))
            spawned.Add(this);
    }

    protected override void OnDespawned() => spawned.Remove(this);
}
