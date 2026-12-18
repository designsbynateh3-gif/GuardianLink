using System;
using System.Collections.Generic;
using System.Linq;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Policy
{
    public class Schedule
    {
        public int Id { get; set; }
        public string Name { get; set; } = "School";
        public List<DayOfWeek> Days { get; set; } = new();
        public TimeSpan Start { get; set; }
        public TimeSpan End { get; set; }
        public bool BlockGames { get; set; } = true;
        public bool BlockVideo { get; set; } = true;
        public bool BlockSocial { get; set; } = true;
        public bool BlockInternet { get; set; } = false;

        public bool IsActiveNow(DateTime now)
        {
            if (!Days.Contains(now.DayOfWeek)) return false;
            var t = now.TimeOfDay;

            // Support ranges that cross midnight (e.g. bedtime 10 PM - 7 AM).
            if (Start <= End)
                return t >= Start && t <= End;
            else
                return t >= Start || t <= End;
        }
    }

    public static class ScheduleRepository
    {
        public static void Save(Schedule s)
        {
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            if (s.Id == 0)
            {
                cmd.CommandText = @"
                    INSERT INTO Schedules (Name, DaysOfWeek, StartTime, EndTime, BlockGames, BlockVideo, BlockSocial, BlockInternet)
                    VALUES ($name, $days, $start, $end, $games, $video, $social, $internet)";
            }
            else
            {
                cmd.CommandText = @"
                    UPDATE Schedules SET Name=$name, DaysOfWeek=$days, StartTime=$start, EndTime=$end,
                        BlockGames=$games, BlockVideo=$video, BlockSocial=$social, BlockInternet=$internet
                    WHERE Id=$id";
                cmd.Parameters.AddWithValue("$id", s.Id);
            }
            cmd.Parameters.AddWithValue("$name", s.Name);
            cmd.Parameters.AddWithValue("$days", string.Join(",", s.Days));
            cmd.Parameters.AddWithValue("$start", s.Start.ToString());
            cmd.Parameters.AddWithValue("$end", s.End.ToString());
            cmd.Parameters.AddWithValue("$games", s.BlockGames ? 1 : 0);
            cmd.Parameters.AddWithValue("$video", s.BlockVideo ? 1 : 0);
            cmd.Parameters.AddWithValue("$social", s.BlockSocial ? 1 : 0);
            cmd.Parameters.AddWithValue("$internet", s.BlockInternet ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        public static List<Schedule> GetAll()
        {
            var list = new List<Schedule>();
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, Name, DaysOfWeek, StartTime, EndTime, BlockGames, BlockVideo, BlockSocial, BlockInternet FROM Schedules";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var days = reader.GetString(2).Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(d => Enum.Parse<DayOfWeek>(d)).ToList();

                list.Add(new Schedule
                {
                    Id = reader.GetInt32(0),
                    Name = reader.GetString(1),
                    Days = days,
                    Start = TimeSpan.Parse(reader.GetString(3)),
                    End = TimeSpan.Parse(reader.GetString(4)),
                    BlockGames = reader.GetInt32(5) == 1,
                    BlockVideo = reader.GetInt32(6) == 1,
                    BlockSocial = reader.GetInt32(7) == 1,
                    BlockInternet = reader.GetInt32(8) == 1
                });
            }
            return list;
        }

        /// Convenience helper used by the first-run wizard to create the two default schedules.
        public static void CreateDefaultSchoolAndBedtime(TimeSpan schoolStart, TimeSpan schoolEnd,
            TimeSpan bedStart, TimeSpan bedEnd, bool blockGamesAtSchool, bool blockVideoAtSchool, bool blockSocialAtSchool)
        {
            var weekdays = new List<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };
            var everyDay = Enum.GetValues<DayOfWeek>().ToList();

            Save(new Schedule
            {
                Name = "School",
                Days = weekdays,
                Start = schoolStart,
                End = schoolEnd,
                BlockGames = blockGamesAtSchool,
                BlockVideo = blockVideoAtSchool,
                BlockSocial = blockSocialAtSchool,
                BlockInternet = false
            });

            Save(new Schedule
            {
                Name = "Bedtime",
                Days = everyDay,
                Start = bedStart,
                End = bedEnd,
                BlockGames = true,
                BlockVideo = true,
                BlockSocial = true,
                BlockInternet = false
            });
        }
    }
}
