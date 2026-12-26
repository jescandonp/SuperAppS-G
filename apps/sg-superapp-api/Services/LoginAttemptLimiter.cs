using System.Collections.Concurrent;

namespace Sg.SuperApp.Api.Services;

/// <summary>
/// Limita los intentos de login fallidos por usuario y por IP en memoria. Tras
/// <see cref="MaxFailures"/> fallos dentro de <see cref="Window"/> bloquea esa clave hasta que
/// pase la ventana. Es una defensa basica contra adivinar claves; no sustituye un WAF.
/// </summary>
public sealed class LoginAttemptLimiter
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, List<DateTime>> _failures = new();
    private readonly Func<DateTime> _clock;

    public LoginAttemptLimiter() : this(() => DateTime.UtcNow)
    {
    }

    public LoginAttemptLimiter(Func<DateTime> clock)
    {
        _clock = clock;
    }

    public bool IsBlocked(string username, string remoteIp)
        => Count(UserKey(username)) >= MaxFailures || Count(IpKey(remoteIp)) >= MaxFailures * 4;

    public void RegisterFailure(string username, string remoteIp)
    {
        Add(UserKey(username));
        Add(IpKey(remoteIp));
    }

    public void RegisterSuccess(string username)
        => _failures.TryRemove(UserKey(username), out _);

    private static string UserKey(string username) => "u:" + (username ?? string.Empty).Trim().ToLowerInvariant();

    private static string IpKey(string remoteIp) => "i:" + remoteIp;

    private int Count(string key)
    {
        if (!_failures.TryGetValue(key, out var list))
        {
            return 0;
        }

        lock (list)
        {
            Prune(list);
            return list.Count;
        }
    }

    private void Add(string key)
    {
        var list = _failures.GetOrAdd(key, _ => new List<DateTime>());
        lock (list)
        {
            Prune(list);
            list.Add(_clock());
        }
    }

    private void Prune(List<DateTime> list)
    {
        var cutoff = _clock() - Window;
        list.RemoveAll(moment => moment < cutoff);
    }
}
