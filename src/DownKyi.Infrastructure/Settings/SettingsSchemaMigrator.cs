using DownKyi.Application.FileName;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.Settings.Models;

namespace DownKyi.Infrastructure.Settings;

internal sealed record SettingsMigrationResult(bool Migrated, bool IsFutureSchema);

internal static class SettingsSchemaMigrator
{
    public static SettingsMigrationResult Migrate(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.SchemaVersion > ApplicationSettingsValidator.CurrentSchemaVersion)
        {
            return new SettingsMigrationResult(Migrated: false, IsFutureSchema: true);
        }

        var migrated = false;
        if (settings.SchemaVersion < 0)
        {
            settings.SchemaVersion = 0;
            migrated = true;
        }

        while (settings.SchemaVersion < ApplicationSettingsValidator.CurrentSchemaVersion)
        {
            switch (settings.SchemaVersion)
            {
                case 0:
                    MigrateVersionZeroToOne(settings);
                    migrated = true;
                    break;
                case 1:
                    MigrateVersionOneToTwo(settings);
                    migrated = true;
                    break;
                default:
                    throw new InvalidOperationException(
                        $"No settings migration exists for schema {settings.SchemaVersion}.");
            }
        }

        return new SettingsMigrationResult(migrated, IsFutureSchema: false);
    }

    private static void MigrateVersionZeroToOne(AppSettings settings)
    {
        settings.SchemaVersion = 1;
    }

    private static void MigrateVersionOneToTwo(AppSettings settings)
    {
        var legacyDefault = ApplicationSettingsDefaults.FileNameParts
            .SetItem(0, FileNamePart.MainTitle);
        if (settings.Video?.FileNameParts?.SequenceEqual(legacyDefault) == true)
        {
            settings.Video.FileNameParts = ApplicationSettingsDefaults.FileNameParts;
        }
        settings.SchemaVersion = 2;
    }
}
