using System.Threading.Channels;

namespace Desk.Api.Retention;

/// <summary>
/// Asks the idle <see cref="RetentionPurgeTimer"/> to run a check now, off the caller's path (#639, A-632-2): the
/// anonymous access-request submit uses it instead of purging inline, so its answer never waits on a purge. The check
/// is the usual one (clock reads, then every slot if any is due).
/// </summary>
public sealed class RetentionNudge
{
    private readonly Channel<bool> _nudges = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    /// <summary>Never blocks and never throws; nudges that arrive while one is pending are merged.</summary>
    public void Nudge() => _nudges.Writer.TryWrite(true);

    /// <summary>The pending nudges the timer reads (at most one).</summary>
    internal ChannelReader<bool> Reader => _nudges.Reader;
}
