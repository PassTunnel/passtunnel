using System.Security.Cryptography;
using PassTunnel.App.Live;
using PassTunnel.App.Windows;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// As far as Windows Hello answers on a machine without a PIN, where nobody could confirm anything. That every use asks is tried by hand.
internal static class WindowsHelloChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("Windows Hello: bytes go to Windows and come back", Buffers),
        ("Windows Hello: a key that is not there is missing, and nobody is asked", Missing),
        ("Windows Hello: without a PIN no key is made", WithoutPin),
        ("Windows Hello: a question that was called off before is not asked", CalledOff)
    ];

    private static WindowsHello Other() => new($"PassTunnel check {Guid.NewGuid():N}");

    private static void Buffers()
    {
        var bytes = RandomNumberGenerator.GetBytes(300);
        That(WindowsHello.ThroughBuffer(bytes).AsSpan().SequenceEqual(bytes), "other bytes came back");
    }

    private static void Missing()
    {
        var hello = Other();
        var answer = hello.Sign(new byte[32], CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"      sign: {answer.Outcome}, {answer.Detail}");
        That(answer is { Outcome: HelloOutcome.KeyMissing, Signature: null }, $"{answer.Outcome}, {answer.Detail}");
    }

    private static void WithoutPin()
    {
        var hello = Other();
        var isAvailable = hello.IsAvailable().GetAwaiter().GetResult();
        Console.WriteLine($"      available: {isAvailable}");
        if (isAvailable) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var answer = hello.Prepare(limit.Token).GetAwaiter().GetResult();
        Console.WriteLine($"      prepare: {answer.Outcome}, {answer.Detail}");
        That(answer.Outcome != HelloOutcome.Confirmed && answer.Outcome != HelloOutcome.KeyMissing, $"{answer.Outcome}, {answer.Detail}");
    }

    private static void CalledOff()
    {
        var hello = Other();
        using var already = new CancellationTokenSource();
        already.Cancel();
        That(hello.Sign(new byte[32], already.Token).GetAwaiter().GetResult().Outcome == HelloOutcome.Cancelled, "it asked");
        That(hello.Prepare(already.Token).GetAwaiter().GetResult().Outcome == HelloOutcome.Cancelled, "it asked");
    }
}
