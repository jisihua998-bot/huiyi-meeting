using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Huiyi
{
    internal sealed partial class MainDesk
    {
        private void InitializeWorkspace(Func<ModifierKeys> modifiers)
        {
            settings.Changed += TranslationSettingsChanged;
            Window.Closed += delegate { settings.Changed -= TranslationSettingsChanged; };
            LinkButton("PrepareFiles", "Materials");
            LinkButton("PrepareTerms", "TermBank");
            LinkButton("OpenRecords", "Meetings");
            LinkButton("ConfigureAudio", "MeetingConfig");
            for (int index = 0; index < 3; index++)
            {
                var example = Get<Button>("Fill" + index);
                example.Click += delegate {
                    if (input.Text.Length > 0) return;
                    input.Text = example.Content.ToString();
                    input.Focus();
                    input.SelectAll();
                };
            }
            Get<Button>("ClearInput").Click += delegate {
                ResetTranslation();
                input.Clear();
                InputChanged();
                input.Focus();
            };
            Get<Button>("CancelTranslation").Click += delegate { CancelTranslation(); };
            Get<Button>("JumpLatest").Click += delegate {
                follow = true;
                scroll.ScrollToEnd();
                Get<Button>("JumpLatest").Visibility = Visibility.Collapsed;
            };
            Get<Border>("AnswerCard").SizeChanged += delegate(object sender, SizeChangedEventArgs e) {
                Get<Viewbox>("ReplyIcon").Visibility = Show(e.NewSize.Width >= 340);
            };
            Window.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Escape && typed != null && input.IsKeyboardFocusWithin)
                {
                    e.Handled = true;
                    CancelTranslation();
                }
                if (e.Key >= Key.D1 && e.Key <= Key.D3 && modifiers() == ModifierKeys.Control)
                {
                    e.Handled = true;
                    if (!e.IsRepeat) SelectPanel(e.Key - Key.D1, true);
                }
            };
            Get<TextBlock>("OutputHint").Text = DefaultOutputHint;
            UpdateWelcome();
        }

        private const string DefaultOutputHint = "译文会显示在这里。指向英文单词可以查看音标和拼音近读。";

        private void FitHome()
        {
            double height = Window.ActualHeight;
            bool compact = height < 700;
            bool minimal = height < 610;
            Get<Canvas>("WelcomeArt").Visibility = Show(!compact);
            Get<Border>("WelcomeIntro").Visibility = Show(!minimal);
            Get<TextBlock>("WelcomeTitle").Margin = new Thickness(0, compact ? 0 : 10, 0, 6);
            Get<Border>("WelcomeIntro").Padding = new Thickness(12, compact ? 10 : 19, 12, compact ? 10 : 19);
            Get<TextBlock>("ToolsTitle").Margin = new Thickness(0, minimal ? 0 : compact ? 8 : 18, 0, 2);
            Get<TextBlock>("ExampleTitle").Visibility = Show(!minimal);
            for (int i = 0; i < 3; i++)
            {
                var example = Get<Button>("Fill" + i);
                example.Margin = new Thickness(0, compact ? 4 : 8, 0, 0);
                example.MinHeight = compact ? 29 : 34;
                example.Padding = compact ? new Thickness(10, 3, 10, 3) : new Thickness(10, 6, 10, 6);
            }
        }

        private void LinkButton(string name, string target)
        {
            var button = Get<Button>(target);
            Get<Button>(name).Click += delegate {
                if (button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            };
        }

        private void UpdateWelcome()
        {
            bool reading = Get<Grid>("ReplyPanel").Visibility != Visibility.Visible;
            bool welcome = reading && !busyListening && rows.Count == 0;
            Get<ScrollViewer>("Welcome").Visibility = Show(welcome);
            Get<Grid>("Focus0").Visibility = Get<Grid>("Focus1").Visibility = Show(reading && !welcome);
            Get<Button>("ConfigureAudio").Visibility = Show(!busyListening);
        }

        private void TranslationSettingsChanged()
        {
            if (typed != null)
            {
                ResetTranslation();
                writeNotice.Text = "设置已更新，请重新翻译";
                InputChanged();
            }
            else wordGuide.CancelLookup();
            KeyStatus();
        }

        private void ResetTranslation()
        {
            var previous = typed;
            typed = null;
            if (previous != null) previous.Cancel();
            wordGuide.Reset();
            copy.IsEnabled = false;
            writeNotice.Text = "";
            Get<TextBlock>("OutputHint").Text = DefaultOutputHint;
        }

        private void CancelTranslation()
        {
            if (typed == null) return;
            ResetTranslation();
            writeNotice.Text = "已取消";
            InputChanged();
            input.Focus();
        }
    }
}
