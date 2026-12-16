using CallJot.Settings;

namespace CallJot.Transcription;

internal sealed record InferencePlan(ModelSettings? Speech, ModelSettings? Summary, string SpeechPrompt, string SummaryPrompt)
{
    public override string ToString() => $"Speech={Speech?.Mode ?? ModelMode.Local}, Summary={Summary != null}";
    internal bool Normalize { get; init; }
    internal bool Denoise { get; init; }

    internal static InferencePlan Create(ModelSettings settings, string prompt, bool offline)
    {
        ModelSettings? Resolve(ModelMode mode)
        {
            var service = settings.Service(mode);
            if (!service.Enabled) return null;
            var request = service.Request(mode);
            if (offline && !ModelSettings.IsLocalEndpoint(request.Endpoint())) return null;
            if (string.IsNullOrWhiteSpace(request.Model)) throw new ArgumentException("请在 AI 设置中填写模型名称。");
            return request;
        }
        var speech = Resolve(ModelMode.Audio);
        var summary = Resolve(ModelMode.Chat);
        if (summary != null) summary = summary with { SummaryPreset = settings.ActivePreset, SummaryTemplates = settings.SummaryTemplates,
            ContextTokens = Math.Clamp(settings.ContextTokens, 2048, 131072) };
        // A summary instruction must never be silently forwarded to the speech provider.
        bool summarize = summary != null || settings.Service(ModelMode.Chat).Enabled;
        string hint = Hotwords.Prompt(Hotwords.Normalize(settings.Hotwords), summarize ? "" : prompt);
        return new(speech, summary, hint, summary == null ? "" : prompt)
            { Normalize = settings.NormalizeSpeech, Denoise = settings.DenoiseSpeech };
    }

    internal InferencePlan Personalize(CallJot.Storage.RecordingFile file)
    {
        string prompt = string.IsNullOrWhiteSpace(file.PersonalVocabulary) ? SpeechPrompt :
            Hotwords.Prompt(Hotwords.Normalize(file.PersonalVocabulary), SpeechPrompt);
        var summary = Summary;
        if (summary != null && !string.IsNullOrWhiteSpace(file.PersonalTemplate))
            summary = summary with { SummaryPreset = "自定义", SummaryTemplates = new() { ["自定义"] = file.PersonalTemplate } };
        return this with { SpeechPrompt = prompt, Summary = summary };
    }

    internal string Consent(ModelSettings request, string fileName, int bookmarks = 0)
    {
        var endpoint = request.Endpoint();
        string target = ModelSettings.IsLocalEndpoint(endpoint) ? "本机服务" : "远程服务";
        string scope = request.Mode == ModelMode.Audio
            ? "将发送降采样后的音频，不含视频画面。" + (SpeechPrompt.Length == 0 ? "" : $"\n随音频发送的热词和提示词\n{SpeechPrompt}")
            : $"将发送完整转写和「{request.ActivePreset}」模板，不发送音频。" +
              (SummaryPrompt.Length == 0 ? "" : "\n包含本次摘要要求。") +
              (bookmarks == 0 ? "" : $"\n包含 {bookmarks} 个重点标记时间。");
        return $"{fileName}\n\n{target} · {request.Model}\n{endpoint.AbsoluteUri}\n\n{scope}\n\n请确认服务可信且已获分享授权。";
    }
}
