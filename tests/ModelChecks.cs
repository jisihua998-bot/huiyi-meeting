using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Huiyi
{
    internal static partial class Checks
    {
        private static void ModelChecks(string root)
        {
            var mini = TextModel.OpenAI.Single(m => m.Id == Preferences.DefaultModel);
            Must(mini.TranslationSample() == 0.0375m && mini.MeetingSample(30, true) == 0.1575m &&
                mini.MeetingSample(60, false) == 0.045m && mini.MeetingSample(120, true) == 0.63m,
                "Reference costs must scale with duration and charge single-track audio only once.");

            string path = Path.Combine(root, "model-settings.json");
            File.WriteAllText(path, Json.Encode(new {model="legacy-model", protectedKey=""}));
            var prefs = new Preferences(path); prefs.Load();
            var dialog = Assets.Read<Window>("Settings.xaml");
            try
            {
                var models = new ModelSelection(dialog, prefs);
                models.Show(Provider.OpenAI);
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = dialog.Top = -15000;
                dialog.MaxHeight = 480;
                dialog.ShowActivated = false;
                dialog.Show();
                dialog.UpdateLayout();
                var scroll = Descendants<ScrollViewer>(dialog).First(s => s.Content is StackPanel);
                var save = (Button)dialog.FindName("Save");
                Must(scroll.ScrollableHeight > 0 && save.TranslatePoint(new Point(0, save.ActualHeight), dialog).Y <= dialog.ActualHeight,
                    "The model table must scroll without displacing Save on a small display.");
                Snap(dialog, Path.Combine(root, "compact-settings.png"));
                var live = (ComboBox)dialog.FindName("ModelChoice");
                var meeting = (ComboBox)dialog.FindName("MeetingModelChoice");
                var custom = (TextBox)dialog.FindName("Model");
                var deep = (ComboBox)dialog.FindName("DeepChoice");
                var legacy = models.Profile(Provider.OpenAI, "", false);
                Must(legacy.Model == "legacy-model" && legacy.MeetingModel == legacy.Model &&
                    custom.Visibility == Visibility.Visible && ((TextBlock)dialog.FindName("LiveRate")).Text.Contains("暂无"),
                    "A legacy custom ID must remain usable for both jobs without an invented price.");
                custom.Text = "two words";
                Must(!models.Valid(Provider.OpenAI), "Invalid custom model accepted.");
                live.SelectedValue = "gpt-6-luna";
                meeting.SelectedValue = "gpt-6.2-sol";
                Must(custom.Visibility == Visibility.Collapsed && models.Valid(Provider.OpenAI) &&
                    ((TextBlock)dialog.FindName("LiveRate")).Text.Contains("$0.10") &&
                    ((TextBlock)dialog.FindName("MeetingRate")).Text.Contains("$10.00"), "Picker prices did not follow the selected models.");
                models.Show(Provider.DeepSeek);
                Must(deep.Items.Count == 2 && (string)deep.SelectedValue == Preferences.DeepSeekModel &&
                    ((StackPanel)dialog.FindName("OpenOptions")).Visibility == Visibility.Collapsed, "DeepSeek model list or pricing crossed providers.");
                deep.SelectedIndex = 1;
                ((TextBox)dialog.FindName("DeepModel")).Text = " custom-deep ";
                var shared = models.Profile(Provider.DeepSeek, "", false);
                Must(shared.Model == "custom-deep" && shared.MeetingModel == shared.Model, "DeepSeek needs one shared text model.");
                models.Show(Provider.OpenAI);
                prefs.Save(models.Profile(Provider.OpenAI, "model-fixture", true));
                prefs.Save(shared);
                var loaded = new Preferences(path); loaded.Load();
                var open = loaded.For(Provider.OpenAI);
                Must(open.Model == "gpt-6-luna" && open.MeetingModel == "gpt-6.2-sol" && open.ForMeeting().Key == "model-fixture" &&
                    loaded.Active.Model == shared.Model && loaded.Active.MeetingModel == shared.Model, "Saved model choices did not survive a restart.");
            }
            finally { dialog.Close(); }
            Console.WriteLine("PASS  legacy custom IDs, separate OpenAI model selections, DeepSeek shared model and reference costs");
        }
    }
}
