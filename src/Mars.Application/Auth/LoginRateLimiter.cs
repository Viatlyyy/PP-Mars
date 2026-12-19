using System.Net;

namespace Mars.Application.Auth;

[AttributeUsage(AttributeTargets.Method)]
public sealed class LimitLoginAttribute : Attribute;

public sealed class LoginRateLimiter(TimeProvider time)
{
    private const int PerSourceLimit = 18;
    private const int AllSourcesLimit = 300;
    private readonly object sync = new();
    private readonly Dictionary<IPAddress, int> sources = new();
    private int total;
    private DateTimeOffset resetAt;
    private bool globalRejectionRecorded;

    public (bool Allowed, bool Audit, int RetryAfter) Acquire(IPAddress? source)
    {
        var now = time.GetUtcNow();
        lock (sync)
        {
            if (now >= resetAt)
            {
                sources.Clear();
                total = 0;
                globalRejectionRecorded = false;
                resetAt = now.AddMinutes(1);
            }

            var remaining = Math.Max(1, (int)Math.Ceiling((resetAt - now).TotalSeconds));
            if (total >= AllSourcesLimit)
            {
                var audit = !globalRejectionRecorded;
                globalRejectionRecorded = true;
                return (false, audit, remaining);
            }

            var address = source?.IsIPv4MappedToIPv6 == true ? source.MapToIPv4() : source ?? IPAddress.None;
            var count = sources.GetValueOrDefault(address);
            if (count >= PerSourceLimit)
            {
                if (count == PerSourceLimit)
                    sources[address]++;
                return (false, count == PerSourceLimit, remaining);
            }

            sources[address] = count + 1;
            total++;
            return (true, false, 0);
        }
    }
}
