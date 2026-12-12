using System.Reflection;

namespace TFM.Nucleus.Data.Settings.Tests.TestDoubles;

/// <summary>
/// Stands in front of a real <see cref="IObjectDataManager"/>: counts the calls that reach it, and
/// fails them on request the way a database that has gone away does. A proxy, so every member of
/// the interface forwards without this file restating it.
/// </summary>
public class CountingDataManager : DispatchProxy
{
    private IObjectDataManager _target = null!;
    private int _calls;

    /// <summary>How many calls have reached the database's manager.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>While true every call throws a <see cref="DatabaseException"/> instead of running.</summary>
    public bool Failing { get; set; }

    public static (IObjectDataManager Manager, CountingDataManager Counter) Over(IObjectDataManager target)
    {
        IObjectDataManager proxy = Create<IObjectDataManager, CountingDataManager>();
        CountingDataManager counter = (CountingDataManager)(object)proxy;
        counter._target = target;
        return (proxy, counter);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        Interlocked.Increment(ref _calls);
        if (Failing)
            throw new DatabaseException("The test database is unavailable.", DatabaseErrorKind.ConnectionFailed, transient: false, innerException: null);

        try
        {
            return targetMethod.Invoke(_target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
