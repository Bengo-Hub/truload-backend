using Microsoft.EntityFrameworkCore;

namespace TruLoad.Backend.Common;

/// <summary>
/// Prefix for in-process cache keys holding database rows or settings.
///
/// One API process serves several databases: the shared database (including the test site,
/// kuraweightest) and dedicated tenant databases (KURA live on kuraweigh). Ids, settings,
/// tolerances and integration credentials differ between them, so a cache key without the
/// database name lets one database's value answer for another, for example test eCitizen
/// credentials served to live, or a case status id from one database written into the other.
/// </summary>
public static class DatabaseCacheScope
{
    public static string Of(DbContext context) => context.Database.GetDbConnection().Database;
}
