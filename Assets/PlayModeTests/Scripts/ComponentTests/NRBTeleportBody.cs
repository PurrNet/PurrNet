using PurrNet;

public class NRBTeleportBody : NetworkIdentity
{
    public static NRBTeleportBody localInstance;

    public NetworkRigidbody nrb { get; private set; }

    private void Awake() => nrb = GetComponent<NetworkRigidbody>();

    protected override void OnEarlySpawn() => gameObject.SetActive(true);

    protected override void OnSpawned() => localInstance = this;

    protected override void OnDespawned()
    {
        if (localInstance == this)
            localInstance = null;
    }
}
