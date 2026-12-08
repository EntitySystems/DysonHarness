namespace DysonHarness;

public static class DysonBusScopes
{
    public const string Wildcard = "*";

    public static string Session(Guid persistenceId) => $"session:{persistenceId:D}";

    public static string Subject(string subjectId) => $"subject:{subjectId}";

    public static string Host(Guid hostId) => $"host:{hostId:D}";

    public static string WorkDirectory(Guid id) => $"workdir:{id:D}";

    /// <summary>A paired remote PC (its install id); the master machine republishes that peer's hub pushes here.</summary>
    public static string RemotePeer(Guid peerId) => $"remotepeer:{peerId:D}";
}
