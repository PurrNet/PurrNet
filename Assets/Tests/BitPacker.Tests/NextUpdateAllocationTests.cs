using NUnit.Framework;
using PurrNet;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;

/// <summary>
/// Host migration waits frame by frame for up to a minute, so a frame of waiting must not allocate.
/// </summary>
public class NextUpdateAllocationTests
{
    private bool _stop;
    private int _updates;

    [TearDown]
    public void StopWaiting()
    {
        _stop = true;
        UnityLatestUpdate.RunNextUpdate();
    }

    [Test]
    public void WaitingAFrameDoesNotAllocate()
    {
        _stop = false;
        _updates = 0;
        Wait();

        // The first rounds grow the lists and compile the methods.
        for (var i = 0; i < 8; i++)
            UnityLatestUpdate.RunNextUpdate();
        Assert.AreEqual(8, _updates, "One step for each update.");

        Assert.That(() => UnityLatestUpdate.RunNextUpdate(), Is.Not.AllocatingGCMemory());
        Assert.AreEqual(9, _updates);
    }

    private async void Wait()
    {
        while (!_stop)
        {
            await UnityLatestUpdate.NextUpdate();
            _updates++;
        }
    }
}
