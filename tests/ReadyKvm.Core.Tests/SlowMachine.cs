using System.Diagnostics;

namespace ReadyKvm.Core.Tests;

/// <summary>
/// A busy build machine can stop a test for up to a second at any moment. A hand on a mouse doesn't stop like that, and
/// Ready KVM rightly treats a long pause as the end of a push. So these count a push from its start again after a
/// standstill, instead of taking the machine's pause for something Ready KVM did.
/// </summary>
internal static class SlowMachine
{
    private const int GiveUpMs = 30_000;

    /// <summary>
    /// Repeats a movement until it did what it should (it returns true). Fails if that takes a push longer than
    /// <paramref name="atMostMs"/> without a standstill. What Ready KVM does with a movement counts.
    /// </summary>
    public static async Task PushUntil(Func<bool> move, int atMostMs)
    {
        const int standstillMs = 50, marginMs = 200;
        var all = Stopwatch.StartNew();
        var push = Stopwatch.StartNew();
        var sinceLast = Stopwatch.StartNew();
        while (true)
        {
            if (sinceLast.ElapsedMilliseconds > standstillMs)
            {
                push.Restart();
            }

            if (move())
            {
                return;
            }

            Assert.True(push.ElapsedMilliseconds < atMostMs + marginMs, $"still held after a push of {push.ElapsedMilliseconds} ms");
            Assert.True(all.ElapsedMilliseconds < GiveUpMs, "still held after 30 s of pushing with pauses");
            sinceLast.Restart();
            await Task.Delay(8);
        }
    }

    /// <summary>Repeats a movement for a while, without a pause that would end the push.</summary>
    public static async Task PushFor(Action move, int ms)
    {
        const int standstillMs = 400; // KvmEngine's PushGapMs is 500
        var all = Stopwatch.StartNew();
        var push = Stopwatch.StartNew();
        var sinceLast = Stopwatch.StartNew();
        while (push.ElapsedMilliseconds < ms)
        {
            if (sinceLast.ElapsedMilliseconds > standstillMs)
            {
                push.Restart();
            }

            move();
            Assert.True(all.ElapsedMilliseconds < GiveUpMs, "this machine is too busy to test a push");
            sinceLast.Restart();
            await Task.Delay(15);
        }
    }

    /// <summary>How long something takes that must never wait: the quickest of a few tries.</summary>
    public static long QuickestOf(int tries, Action action) => Enumerable.Range(0, tries).Min(_ =>
    {
        var clock = Stopwatch.StartNew();
        action();
        return clock.ElapsedMilliseconds;
    });
}
