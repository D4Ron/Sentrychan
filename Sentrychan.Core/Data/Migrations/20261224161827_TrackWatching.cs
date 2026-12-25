using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sentrychan.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class TrackWatching : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Until now one number said both what was downloaded and what was watched, so nobody loses a tick
            // they gave themselves, but an episode this app downloaded was only ever ticked by the download.
            // Those start as unwatched. A batch has no episode number: its show starts over entirely.
            // So does a season whose count is past its own end (episode 181 of 13): that was the whole
            // show's numbering, and would tick episodes that don't exist.
            migrationBuilder.Sql("""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 3000)
                INSERT INTO WatchHistory (SeriesId, EpisodeNumber, WatchedAt, Source)
                SELECT s.Id, n.i, s.AddedAt, 'Seen'
                FROM Series s JOIN n ON n.i <= s.LastEpisodeNumber
                WHERE (s.TotalEpisodes IS NULL OR s.TotalEpisodes <= 1 OR s.LastEpisodeNumber <= s.TotalEpisodes)
                  AND NOT EXISTS (SELECT 1 FROM DownloadJobs j
                                  WHERE j.SeriesId = s.Id AND j.Status = 'Completed' AND (j.EpisodeNumber = n.i OR j.EpisodeNumber <= 0));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM WatchHistory WHERE Source IN ('Seen', 'Started');");
        }
    }
}
