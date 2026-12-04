using System.Reflection;

namespace TruLoad.Backend.Data.Migrations;

/// <summary>
/// Helper to read SQL scripts from embedded resources for EF Core migrations.
/// </summary>
public static class MigrationScriptHelper
{
    private static readonly Assembly Assembly = typeof(MigrationScriptHelper).Assembly;

    /// <summary>
    /// Reads a SQL script from embedded resources.
    /// Script must be located in "Data/Migrations/Scripts/" as per project structure.
    /// </summary>
    /// <param name="scriptName">The name of the script file (e.g., "CreateRegularViews.sql")</param>
    /// <returns>The SQL script content</returns>
    /// <exception cref="FileNotFoundException">Thrown if the script is not found in embedded resources</exception>
    public static string GetScript(string scriptName)
    {
        // Manifest resource names use dots instead of slashes
        var resourceName = $"TruLoad.Backend.Data.Migrations.Scripts.{scriptName}";
        
        using var stream = Assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            // Try to find it if we got the namespace wrong
            var availableResources = Assembly.GetManifestResourceNames();
            var possibleMatch = availableResources.FirstOrDefault(r => r.EndsWith(scriptName, StringComparison.OrdinalIgnoreCase));
            
            if (possibleMatch != null)
            {
                using var fallbackStream = Assembly.GetManifestResourceStream(possibleMatch);
                using var fallbackReader = new StreamReader(fallbackStream!);
                return fallbackReader.ReadToEnd();
            }

            throw new FileNotFoundException($"SQL script '{scriptName}' not found as embedded resource. Expected: {resourceName}. Available: {string.Join(", ", availableResources)}");
        }

        using var reader = new StreamReader(stream);
        var script = reader.ReadToEnd();
        return scriptName == LegacySharedViewsScript ? WrapLegacyViewsScript(script) : script;
    }

    /// <summary>
    /// The view script that several older migrations replay. It always holds the newest view
    /// definitions, so replaying it inside an older migration (a new database built from scratch)
    /// can reference a column a later migration adds. New view changes use a dated copy instead
    /// (for example CreateMaterializedViews_20261204_OverloadSplit.sql), which is returned as is.
    /// </summary>
    public const string LegacySharedViewsScript = "CreateMaterializedViews.sql";

    /// <summary>
    /// Runs the legacy shared script in a savepoint. If it fails only because a column, table or
    /// function does not exist yet, the views are left as they were and a notice is raised: the
    /// latest migration that touches views rebuilds them from its dated script. Any other error
    /// still fails the migration.
    /// </summary>
    private static string WrapLegacyViewsScript(string script)
    {
        if (script.Contains("$truload_script$"))
            throw new InvalidOperationException("Legacy views script must not contain the wrapper's dollar quote tag.");
        return
            "DO $truload_legacy_views$\n" +
            "BEGIN\n" +
            "    EXECUTE $truload_script$\n" + script + "\n$truload_script$;\n" +
            "EXCEPTION WHEN undefined_column OR undefined_table OR undefined_function THEN\n" +
            "    RAISE NOTICE 'Shared view script skipped (%): a later migration adds what it needs and rebuilds the views.', SQLERRM;\n" +
            "END\n" +
            "$truload_legacy_views$;";
    }
}
