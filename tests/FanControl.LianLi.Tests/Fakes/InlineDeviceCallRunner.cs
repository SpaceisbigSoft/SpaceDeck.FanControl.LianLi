using System;
using System.Threading;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Tests.Fakes;

/// <summary>
/// Runs every bounded call inline and in time, from any number of threads at once, recording nothing:
/// for a test whose subject is not the bound (a plugin reading L-Connect's documents on several build
/// threads, say). <see cref="FakeDeviceCallRunner"/> is the one for a test of the bound itself.
/// </summary>
internal sealed class InlineDeviceCallRunner : IDeviceCallRunner {
    public bool TryRun(
        string operation, Action<CancellationToken> call, int timeoutMilliseconds, Action onTimeout, Action onReturned) {
        try {
            call(CancellationToken.None);
        } finally {
            onReturned();
        }

        return true;
    }
}
