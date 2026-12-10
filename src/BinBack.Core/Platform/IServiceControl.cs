namespace BinBack.Core.Platform;

public enum ServiceDeleteStatus
{
    /// <summary>The service is gone.</summary>
    Deleted,

    /// <summary>Marked for deletion; the Service Control Manager removes it once it is stopped and no longer open (at the latest after a restart).</summary>
    MarkedForDelete,

    /// <summary>No such service.</summary>
    NotFound,
}

/// <summary>Stops and deletes Windows services through the Service Control Manager (spec 7.4).</summary>
public interface IServiceControl
{
    /// <summary>
    /// Stops the service and waits up to 30 s until it has stopped. A missing or already stopped service is fine.
    /// Throws if the stop request fails or the service does not stop in time.
    /// </summary>
    void Stop(string name);

    /// <summary><c>DeleteService</c>; the service's registry key is removed by the Service Control Manager. Throws on failure.</summary>
    ServiceDeleteStatus Delete(string name);
}
