using Kaleidoscope.Services.Database;
using OtterGui.Services;

namespace Kaleidoscope.Services.Resources;

/// <summary>
/// DI-facing partial: adds IRequiredService so OtterGui auto-discovers this type,
/// and provides the KaleidoscopeDbService constructor overload for production DI.
/// The test project compiles only ResourceDbWriter.cs (not this file), so it never
/// sees the KaleidoscopeDbService dependency.
/// </summary>
public sealed partial class ResourceDbWriter : IRequiredService
{
    /// <summary>
    /// Production DI constructor. Looks the writer connection up on every flush (it is replaced when a repair
    /// reopens the database) and shares the db service's write lock.
    /// </summary>
    public ResourceDbWriter(KaleidoscopeDbService db)
        : this(db.GetWriterConnection, db.WriteLock)
    {
    }
}
