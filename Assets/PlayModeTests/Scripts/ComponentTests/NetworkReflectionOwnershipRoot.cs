using PurrNet;

public class NetworkReflectionOwnershipRoot : NetworkIdentity
{
    public static NetworkReflectionOwnershipRoot localInstance;

    public int openCalls { get; private set; }
    public int ownerOnlyCalls { get; private set; }
    public int ownerOnlyBroadcasts { get; private set; }

    public void Open() => openCalls++;

    public void OwnerOnly() => ownerOnlyCalls++;

    public void OwnerOnlyForAll() => ownerOnlyBroadcasts++;

    protected override void OnEarlySpawn() => gameObject.SetActive(true);

    protected override void OnSpawned() => localInstance = this;

    protected override void OnDespawned()
    {
        if (localInstance == this)
            localInstance = null;
    }
}
