using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Library.Migrations;

internal static class MigrationSql
{
    internal static void Apply(MigrationBuilder builder, params string[] scripts)
    {
        foreach (var script in scripts)
        {
            var assembly = typeof(MigrationSql).Assembly;
            var resourceName = $"{typeof(MigrationSql).Namespace}.Sql.{script}.sql";
            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Migration SQL resource is missing: {resourceName}");
            using var reader = new StreamReader(stream);
            builder.Sql(reader.ReadToEnd());
        }
    }
}
