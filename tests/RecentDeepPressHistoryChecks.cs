using System;
using System.IO;
using System.Windows.Forms;
using System.Xml.Serialization;

namespace TrackpadForceClick
{
    internal static class RecentDeepPressHistoryChecks
    {
        internal static int Run()
        {
            var history = new RecentDeepPressHistory(false);
            history.Begin(100);
            history.Recognize(130);
            history.Complete(150, "桌面", 230, "松手", "已结束");
            Check(!history.HasPending && history.Count == 0, "disabled history ignores a deep press");

            history.Begin(200);
            history.Enabled = true;
            history.Recognize(230);
            history.Complete(250, "桌面", 230, "松手", "已结束");
            Check(history.Count == 0, "enabling history mid-press does not record that press");

            for (int i = 0; i < 9; i++)
            {
                int start = 300 + 100 * i;
                history.Begin(start);
                history.Recognize(start + 30);
                history.Complete(start + 50, "桌面", 230, "松手", "entry-" + i);
            }
            string[] entries = history.ToArray();
            Check(entries.Length == 8 && entries[0].Contains("entry-1") && entries[7].Contains("entry-8"),
                "enabled history retains only the eight most recent entries");

            history.Begin(1500);
            history.Recognize(1530);
            history.Enabled = false;
            Check(history.Count == 0 && !history.HasPending, "disabling history clears entries and the pending press");
            history.Enabled = true;
            history.Complete(1550, "桌面", 230, "松手", "已结束");
            Check(history.Count == 0, "re-enabling does not restore a cleared pending press");

            var preferences = new Preferences();
            using (var window = new SettingsWindow(false, true, preferences))
            {
                var option = (CheckBox)window.Controls.Find("RecordRecentDeepPresses", true)[0];
                var recent = (Button)window.Controls.Find("RecentDeepPresses", true)[0];
                Check(!option.Checked && !recent.Enabled, "history control defaults to off");
                option.Checked = true;
                Check(preferences.RecordRecentDeepPresses && recent.Enabled, "selecting the checkbox enables history viewing");
                option.Checked = false;
                Check(!preferences.RecordRecentDeepPresses && !recent.Enabled, "clearing the checkbox disables history viewing");
            }

            var serializer = new XmlSerializer(typeof(Preferences));
            using (var output = new StringWriter())
            {
                preferences.RecordRecentDeepPresses = true;
                serializer.Serialize(output, preferences);
                using (var input = new StringReader(output.ToString()))
                    Check(((Preferences)serializer.Deserialize(input)).RecordRecentDeepPresses, "an explicit opt-in persists");
            }
            return 9;
        }

        private static void Check(bool condition, string purpose)
        {
            if (!condition) throw new InvalidOperationException("Recent deep press history: " + purpose);
        }
    }
}
