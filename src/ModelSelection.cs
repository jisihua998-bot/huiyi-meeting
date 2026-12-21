using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Huiyi
{
    // Each provider keeps its unsaved choices while the user switches between providers.
    internal sealed class ModelSelection
    {
        private sealed class Picker
        {
            private readonly ComboBox choices;
            private readonly TextBox custom;
            internal string Id { get { return (string)choices.SelectedValue ?? custom.Text.Trim(); } }

            internal Picker(ComboBox choices, TextBox custom, string current, Provider provider)
            {
                this.choices = choices;
                this.custom = custom;
                choices.SelectedValuePath = "Tag";
                if (provider == Provider.OpenAI)
                    foreach (var model in TextModel.OpenAI) Add(model.Name, model.Id);
                else Add("DeepSeek Flash", Preferences.DeepSeekModel);
                Add("自定义模型…", null);
                choices.SelectedValue = current;
                if (choices.SelectedIndex < 0)
                {
                    custom.Text = current;
                    choices.SelectedIndex = choices.Items.Count - 1;
                }
                ShowCustom();
                choices.SelectionChanged += delegate { ShowCustom(); };
            }

            private void Add(string name, string id)
            {
                choices.Items.Add(new ComboBoxItem { Content = name, Tag = id, Padding = new Thickness(9,5,9,5) });
            }

            private void ShowCustom()
            {
                custom.Visibility = choices.SelectedValue == null ? Visibility.Visible : Visibility.Collapsed;
            }

            internal bool Valid()
            {
                if (Id.Length > 0 && !Id.Any(Char.IsWhiteSpace)) return true;
                custom.Focus();
                return false;
            }
        }

        private readonly Window dialog;
        private readonly Picker live, meeting, deep;
        private readonly CheckBox includeAudio;

        internal ModelSelection(Window dialog, Preferences settings)
        {
            this.dialog = dialog;
            var open = settings.For(Provider.OpenAI);
            live = new Picker(Get<ComboBox>("ModelChoice"), Get<TextBox>("Model"), open.Model, Provider.OpenAI);
            meeting = new Picker(Get<ComboBox>("MeetingModelChoice"), Get<TextBox>("MeetingModel"), open.MeetingModel, Provider.OpenAI);
            deep = new Picker(Get<ComboBox>("DeepChoice"), Get<TextBox>("DeepModel"), settings.For(Provider.DeepSeek).Model, Provider.DeepSeek);
            includeAudio = Get<CheckBox>("IncludeAudio");
            Get<TextBlock>("PriceDate").Text = "每百万 Token 单价（美元）  ·  " + TextModel.PriceDate;
            Get<ComboBox>("ModelChoice").SelectionChanged += delegate { UpdateEstimates(); };
            Get<ComboBox>("MeetingModelChoice").SelectionChanged += delegate { UpdateEstimates(); };
            Get<TextBox>("Model").TextChanged += delegate { UpdateEstimates(); };
            Get<TextBox>("MeetingModel").TextChanged += delegate { UpdateEstimates(); };
            includeAudio.Checked += delegate { UpdateEstimates(); };
            includeAudio.Unchecked += delegate { UpdateEstimates(); };
            UpdateEstimates();
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)dialog.FindName(name); }

        internal void Show(Provider service)
        {
            Get<StackPanel>("DeepOptions").Visibility = service == Provider.DeepSeek ? Visibility.Visible : Visibility.Collapsed;
            Get<StackPanel>("OpenOptions").Visibility = service == Provider.OpenAI ? Visibility.Visible : Visibility.Collapsed;
        }

        internal bool Valid(Provider service)
        {
            return service == Provider.DeepSeek ? deep.Valid() : live.Valid() && meeting.Valid();
        }

        internal ApiProfile Profile(Provider service, string key, bool remember)
        {
            return service == Provider.DeepSeek ? new ApiProfile(service, key, deep.Id, remember)
                : new ApiProfile(service, key, live.Id, remember, meeting.Id);
        }

        private static string Rates(string id)
        {
            var rate = TextModel.OpenAI.FirstOrDefault(m => m.Id == id);
            if (rate != null) return rate.UnitPrices;
            return id.Length == 0 ? "请填写 API 模型 ID" : "自定义模型暂无内置价格";
        }

        private static string Amount(decimal usd)
        {
            return usd.ToString("0.00##", CultureInfo.InvariantCulture);
        }

        private void UpdateEstimates()
        {
            string liveId = live.Id, meetingId = meeting.Id;
            Get<TextBlock>("LiveRate").Text = Rates(liveId);
            Get<TextBlock>("MeetingRate").Text = Rates(meetingId);
            bool audio = includeAudio.IsChecked == true;
            Get<ItemsControl>("Estimates").ItemsSource = TextModel.OpenAI.Select(model => new {
                model.Name,
                LiveSelected = model.Id == liveId,
                MeetingSelected = model.Id == meetingId,
                Translation = Amount(model.TranslationSample()),
                HalfHour = Amount(model.MeetingSample(30, audio)),
                OneHour = Amount(model.MeetingSample(60, audio)),
                TwoHours = Amount(model.MeetingSample(120, audio))
            }).ToArray();
            Get<TextBlock>("SampleHelp").Text = "绿底为当前选择。翻译 100 句按输入 2 万、输出 5 千 Token 估算。\n"
                + "每小时校对和纪要按输入 3 万、输出 5 千 Token 估算，按短上下文未缓存价。\n"
                + (audio ? "含单音轨录音转写，每分钟 $" + TextModel.FileTranscriptionPerMinute.ToString(CultureInfo.InvariantCulture) + "。"
                         : "已有逐字稿，仅估算校对和纪要。");
        }
    }
}
