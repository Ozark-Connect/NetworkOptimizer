using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetworkOptimizer.Storage.Migrations
{
    /// <summary>
    /// Clears the height band on every wall-kind segment saved before wall heights were honored (doors, windows, and
    /// guardrails keep theirs). An InnerSpace import before 2.12 stored a material's band even with Fill Above &amp; Below
    /// on, where InnerSpace fills the wall to full height; nothing read those bands, so the walls drew and modeled full
    /// height. Honored as they are, they would turn into half walls. The data cannot tell the two cases apart, so every
    /// such band goes and the walls stay as users have always seen them (a re-import or a set height restores a real one).
    /// </summary>
    public partial class ClearImportedWallBands : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE FloorPlans
SET WallsJson = (
  SELECT json_group_array(
    CASE WHEN json_type(w.value, '$.spans') = 'array' THEN json_set(w.value, '$.spans', json((
        SELECT json_group_array(
          CASE WHEN s.type = 'object'
                AND COALESCE(json_extract(w.value, '$.materials[' || s.key || ']'), json_extract(w.value, '$.material'), '') NOT LIKE 'door\_%' ESCAPE '\'
                AND COALESCE(json_extract(w.value, '$.materials[' || s.key || ']'), json_extract(w.value, '$.material'), '') NOT LIKE 'window\_%' ESCAPE '\'
                AND COALESCE(json_extract(w.value, '$.materials[' || s.key || ']'), json_extract(w.value, '$.material'), '') NOT LIKE 'guardrail\_%' ESCAPE '\'
               THEN NULL ELSE json(s.value) END)
        FROM json_each(w.value, '$.spans') s)))
    ELSE json(w.value) END)
  FROM json_each(FloorPlans.WallsJson) w)
WHERE WallsJson IS NOT NULL AND json_valid(WallsJson) AND json_type(WallsJson) = 'array' AND WallsJson LIKE '%""spans""%';");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The cleared bands were never shown or modeled, and which of them were real cannot be known: nothing to restore.
        }
    }
}
