namespace Zenmanage.Flagging;

/// <summary>The usage report of a flag from <c>AllAsync()</c>, sent once: when the flag's value is first read.</summary>
internal sealed class UsageReport(Action send)
{
    private int sent;

    public void SendOnce()
    {
        if (Interlocked.Exchange(ref sent, 1) == 0)
        {
            send();
        }
    }
}
