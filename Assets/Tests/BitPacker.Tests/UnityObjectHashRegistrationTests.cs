using NUnit.Framework;
using PurrNet;
using PurrNet.Packing;
using PurrNet.Utils;
using UnityEngine;

public class HashRegStaticRpcOwner : MonoBehaviour
{
    [ObserversRpc]
    static void OnOwnerEvent(HashRegStaticRpcOwner owner) { }
}

public class HashRegAssetBase : ScriptableObject
{
    public int value;
}

public class HashRegAssetDerived : HashRegAssetBase { }

public static class HashRegAssetBasePacker
{
    public static void WriteHashRegAssetBase(this BitPacker packer, HashRegAssetBase asset)
    {
        Packer<int>.Write(packer, asset ? asset.value : -1);
    }

    public static void ReadHashRegAssetBase(this BitPacker packer, ref HashRegAssetBase asset)
    {
        int v = 0;
        Packer<int>.Read(packer, ref v);
        asset = ScriptableObject.CreateInstance<HashRegAssetBase>();
        asset.value = v;
    }
}

public class HashRegOwnerBase : MonoBehaviour
{
    public int value;
}

public class HashRegOwnerDerived : HashRegOwnerBase
{
    [ObserversRpc]
    static void OnDerivedOwnerEvent(HashRegOwnerDerived owner) { }
}

public static class HashRegOwnerBasePacker
{
    public static void WriteHashRegOwnerBase(this BitPacker packer, HashRegOwnerBase owner)
    {
        Packer<int>.Write(packer, owner ? owner.value : -1);
    }

    public static void ReadHashRegOwnerBase(this BitPacker packer, ref HashRegOwnerBase owner)
    {
        int v = 0;
        Packer<int>.Read(packer, ref v);
        owner = new GameObject("HashRegOwnerBase").AddComponent<HashRegOwnerBase>();
        owner.value = v;
    }
}

public class HashRegDerivedAssetUser : NetworkBehaviour
{
    [ServerRpc]
    void UseDerived(HashRegAssetDerived asset) { }
}

public class UnityObjectHashRegistrationTests
{
    [SetUp]
    public void SetUp() => NetworkManager.LoadOrGenerateHashes();

    [Test]
    public void StaticRpcOwnerUsedAsRpcParameter_HasTypeHash()
    {
        Assert.IsTrue(Hasher.IsRegistered(typeof(HashRegStaticRpcOwner)));
    }

    [Test]
    public void DerivedAssetUsedAsRpcParameter_IsNotHashed()
    {
        Assert.IsFalse(Hasher.IsRegistered(typeof(HashRegAssetDerived)));
    }

    [Test]
    public void DerivedAssetSentAsBase_UsesBasePackerAndKeepsTrailingField()
    {
        var derived = ScriptableObject.CreateInstance<HashRegAssetDerived>();
        derived.value = 42;

        using var packer = BitPackerPool.Get();
        Packer<HashRegAssetBase>.Write(packer, derived);
        Packer<int>.Write(packer, 1234);

        packer.ResetPositionAndMode(true);

        HashRegAssetBase read = null;
        int trailing = 0;
        Packer<HashRegAssetBase>.Read(packer, ref read);
        Packer<int>.Read(packer, ref trailing);

        Assert.AreEqual(42, read.value);
        Assert.AreEqual(1234, trailing);

        Object.DestroyImmediate(derived);
        Object.DestroyImmediate(read);
    }

    [Test]
    public void DerivedStaticRpcOwnerSentAsBase_UsesBasePackerAndKeepsTrailingField()
    {
        Assert.IsTrue(Hasher.IsRegistered(typeof(HashRegOwnerDerived)));

        var derived = new GameObject("HashRegOwnerDerived").AddComponent<HashRegOwnerDerived>();
        derived.value = 42;

        using var packer = BitPackerPool.Get();
        Packer<HashRegOwnerBase>.Write(packer, derived);
        Packer<int>.Write(packer, 1234);

        packer.ResetPositionAndMode(true);

        HashRegOwnerBase read = null;
        int trailing = 0;
        Packer<HashRegOwnerBase>.Read(packer, ref read);
        Packer<int>.Read(packer, ref trailing);

        Assert.AreEqual(42, read.value);
        Assert.AreEqual(1234, trailing);

        Object.DestroyImmediate(derived.gameObject);
        Object.DestroyImmediate(read.gameObject);
    }
}
