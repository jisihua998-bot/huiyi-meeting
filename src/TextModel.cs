using System.Globalization;

namespace Huiyi
{
    internal sealed class TextModel
    {
        internal const string PriceDate = "2026-12-21";
        // Standard short-context prices in USD per million uncached input / output tokens.
        // https://developers.openai.com/api/docs/pricing
        internal static readonly TextModel[] OpenAI = {
            new TextModel("gpt-6-luna", "GPT-6 Luna", 0.10m, 0.50m),
            new TextModel("gpt-5.4-mini", "GPT-5.4 mini", 0.75m, 4.50m),
            new TextModel("gpt-6.1-terra", "GPT-6.1 Terra", 1m, 5m),
            new TextModel("gpt-6.2-sol", "GPT-6.2 Sol", 2m, 10m),
            new TextModel("gpt-5.4", "GPT-5.4", 2.50m, 15m),
            new TextModel("gpt-6.3-astra", "GPT-6.3 Astra", 8m, 40m)
        };
        // https://developers.openai.com/api/docs/models/gpt-transcribe
        internal const decimal FileTranscriptionPerMinute = 0.0045m;
        internal readonly string Id, Name;
        private readonly decimal inputPrice, outputPrice;

        private TextModel(string id, string name, decimal input, decimal output)
        {
            Id = id;
            Name = name;
            inputPrice = input;
            outputPrice = output;
        }

        internal string UnitPrices
        {
            get { return string.Format(CultureInfo.InvariantCulture, "输入 ${0:0.00}   输出 ${1:0.00}", inputPrice, outputPrice); }
        }

        private decimal TextCost(int inputTokens, int outputTokens)
        {
            return (inputTokens * inputPrice + outputTokens * outputPrice) / 1000000m;
        }

        internal decimal TranslationSample()
        {
            return TextCost(20000, 5000);
        }

        internal decimal MeetingSample(int minutes, bool includeRecording)
        {
            decimal text = TextCost(30000, 5000) * minutes / 60m;
            return includeRecording ? text + FileTranscriptionPerMinute * minutes : text;
        }
    }
}
