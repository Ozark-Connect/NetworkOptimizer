using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Alert links that open Device Stats on one device now open that device's own page, as newly raised alerts do.
    /// Only rows whose link names a device move (a link to Device Stats with no device stays); the device comes from
    /// the row's DeviceId, which is what FrameAlertLinksOnTheirMoment and BackfillRemainingAlertLinks wrote into the
    /// link, and the moment from TriggeredAt, which is what their at= was. Matches MonitoringLinks.Device, escaping
    /// included, so a rewritten link is the one the app writes today. Re-running changes nothing: a rewritten row no
    /// longer carries tab=devices.
    /// </summary>
    public partial class PointDeviceAlertLinksAtDevicePage : Migration
    {
        // Text datetimes read back as Unspecified, so the kind is stated rather than assumed.
        private const string AtMs = "(CAST(strftime('%s', TriggeredAt) AS INTEGER) * 1000)";

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($@"
                UPDATE AlertHistory
                SET SourceUrl = '/monitoring/device/' || REPLACE(LOWER(REPLACE(DeviceId, '-', ':')), ':', '%3A')
                    || '?at=' || {AtMs}
                WHERE SourceUrl LIKE '/monitoring?tab=devices%'
                  AND SourceUrl LIKE '%device=%'
                  AND DeviceId IS NOT NULL AND DeviceId <> ''
                  AND TriggeredAt IS NOT NULL;");
        }

        /// <summary>
        /// Deliberately not reversed, as with the two link migrations before it: what this writes is what the app
        /// writes, so an inverse would have to guess which rows it authored. Nothing here changes schema.
        /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
