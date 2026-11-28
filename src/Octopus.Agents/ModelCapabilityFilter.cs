using System.Text.Json;
using System.Text.RegularExpressions;

namespace Octopus.Agents;

/// <summary>
/// Filters out non-chat / non-coding models (image generation, video generation, TTS/STT/audio, music, embeddings,
/// rerankers, moderation) when discovering models from multi-modal gateways (<c>/v1/models</c>, Gemini, CoWork, etc.).
/// Pure <see cref="JsonElement"/> + source-generated <see cref="Regex"/> — NativeAOT safe.
/// </summary>
public static partial class ModelCapabilityFilter
{
    private static readonly HashSet<string> NonChatTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image", "images", "image_generation", "image-generation", "image-edit", "text-to-image", "image-to-image", "text2img", "img2img", "inpainting",
        "video", "videos", "video_generation", "video-generation", "text-to-video", "image-to-video", "text2video", "img2video",
        "audio", "audio_generation", "audio-generation", "audio_speech", "audio-speech", "audio_transcription", "audio-transcription",
        "tts", "text-to-speech", "speech", "voice", "stt", "asr", "transcription", "transcriptions", "speech-to-text", "audio-to-text", "realtime",
        "music", "music_generation", "music-generation", "text-to-music",
        "embedding", "embeddings", "text-embedding", "feature-extraction",
        "rerank", "reranker", "reranking",
        "moderation", "moderations",
        "3d", "text-to-3d", "image-to-3d",
        "ocr",
    };

    private static readonly HashSet<string> ChatEndpointTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "openai", "anthropic", "gemini", "claude", "codex", "chat", "chat_completions", "chat-completions",
        "responses", "openai-response", "openai_response", "messages", "completions", "text",
    };

    private static readonly HashSet<string> NonChatEndpointTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "image", "images", "image-generation", "image_generation", "dalle", "dall-e", "flux", "midjourney", "mj",
        "video", "videos", "video-generation", "video_generation", "kling", "luma", "vidu", "runway", "pika", "hailuo", "sora", "veo", "seedance",
        "audio", "tts", "speech", "stt", "asr", "transcriptions", "translations", "realtime",
        "music", "suno", "udio",
        "embedding", "embeddings", "rerank", "reranker", "moderation", "moderations",
    };

    /// <summary>
    /// Returns <c>true</c> if the model appears to be a text/chat/coding model suitable for coding agents;
    /// returns <c>false</c> when metadata or naming identifies it as an image, video, audio/speech, music,
    /// embedding, reranker, or moderation model.
    /// </summary>
    public static bool IsChatCapable(string? modelId, string? displayName = null, JsonElement? metadata = null)
    {
        if (metadata is { ValueKind: JsonValueKind.Object } obj && IsNonChatByMetadata(obj))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(modelId) && IsNonChatById(modelId.Trim()))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(displayName) && IsNonChatByDisplayName(displayName.Trim()))
        {
            return false;
        }

        return true;
    }

    private static bool IsNonChatByMetadata(JsonElement obj)
    {
        // 1. Explicit model type / mode / category / pipeline_tag / task fields.
        foreach (var prop in new[] { "type", "model_type", "mode", "category", "pipeline_tag", "task" })
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var val = el.GetString()?.Trim();
                if (!string.IsNullOrEmpty(val) && NonChatTypes.Contains(val))
                {
                    return true;
                }
            }
        }

        // 2. Explicit capabilities booleans (e.g. { "capabilities": { "chat": false } }).
        if (obj.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Object)
        {
            if ((caps.TryGetProperty("chat", out var chatEl) && chatEl.ValueKind == JsonValueKind.False)
                || (caps.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.False))
            {
                return true;
            }
        }

        // 3. Output modalities (OpenRouter / models.dev / LiteLLM / NextCoWork):
        //    if output modalities are explicitly listed and do not include "text", it's non-chat.
        if (TryGetOutputModalities(obj, out var outputs) && outputs.Count > 0)
        {
            if (!outputs.Any(m => m.Equals("text", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // 4. Gemini supportedGenerationMethods: must support generateContent when explicitly listed.
        if (TryReadStringArray(obj, "supportedGenerationMethods", out var methods) && methods.Count > 0)
        {
            if (!methods.Any(m => m.Equals("generateContent", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // 5. Gateway endpoint lists (OneAPI / NewAPI): exclude when only non-chat endpoints are declared.
        foreach (var prop in new[] { "supported_endpoint_types", "endpoint_types", "endpoints" })
        {
            if (TryReadStringArray(obj, prop, out var endpoints) && endpoints.Count > 0)
            {
                var hasChat = endpoints.Any(e => ChatEndpointTokens.Contains(e));
                var hasNonChat = endpoints.Any(e => NonChatEndpointTokens.Contains(e));
                if (!hasChat && hasNonChat)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryGetOutputModalities(JsonElement obj, out List<string> values)
    {
        if (TryReadStringArray(obj, "output_modalities", out values)) return true;
        if (obj.TryGetProperty("architecture", out var arch) && arch.ValueKind == JsonValueKind.Object
            && TryReadStringArray(arch, "output_modalities", out values))
        {
            return true;
        }
        if (obj.TryGetProperty("modalities", out var mod) && mod.ValueKind == JsonValueKind.Object
            && TryReadStringArray(mod, "output", out values))
        {
            return true;
        }
        values = [];
        return false;
    }

    private static bool TryReadStringArray(JsonElement obj, string prop, out List<string> values)
    {
        values = [];
        if (!obj.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return false;
        }
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
            {
                values.Add(s.Trim());
            }
        }
        return true;
    }

    private static bool IsNonChatById(string id) =>
        ImageModelIdRegex().IsMatch(id)
        || VideoModelIdRegex().IsMatch(id)
        || AudioSpeechMusicIdRegex().IsMatch(id)
        || EmbeddingRerankModerationIdRegex().IsMatch(id);

    private static bool IsNonChatByDisplayName(string label) =>
        NonChatDisplayNameRegex().IsMatch(label)
        || ImageModelIdRegex().IsMatch(label)
        || VideoModelIdRegex().IsMatch(label)
        || AudioSpeechMusicIdRegex().IsMatch(label);

    // Image generation models (OpenAI DALL-E / GPT Image, xAI Imagine, Google Imagen / NanoBanana / Gemini Image,
    // ByteDance Seedream / SeedEdit, Zhipu CogView, Alibaba Wanx / Qwen Image, Flux, Stable Diffusion / SDXL / SD3,
    // Midjourney, Ideogram, Recraft, Kolors, Kandinsky, Amazon Nova Canvas / Titan Image, Meta Muse Image, etc.)
    [GeneratedRegex(
        @"(?:^|[/\-_.\s])(?:dall-?e|gpt-?image|chatgpt-?image|grok-?imagine|imagen|nano-?banana|seedream|seededit|cogview|wanx|flux|stable-?diffusion|sdxl|sd-?3|midjourney|ideogram|recraft|kolors|kandinsky|playground-v|nova-canvas|titan-image|muse-image|image-01|t2i|i2i|text-to-image|image-to-image|image-gen|image-generation|image-edit|inpaint|upscale|image)(?:$|[/\-_.\s\d])",
        RegexOptions.IgnoreCase)]
    private static partial Regex ImageModelIdRegex();

    // Video generation models (ByteDance Seedance / PixelDance, OpenAI Sora, Google Veo, Kuaishou Kling,
    // Alibaba Wan2 / Wan Video, Zhipu CogVideo, MiniMax Hailuo / Video-01, Vidu, Runway, Luma, Pika, PixVerse,
    // Amazon Nova Reel, Stability Stable Video / SVD, Meta Muse Video, Hunyuan Video, etc.)
    [GeneratedRegex(
        @"(?:^|[/\-_.\s])(?:seedance|pixeldance|sora|veo|kling|klingai|cogvideo|cogvideox|hailuo|vidu|runway|luma|dream-machine|pika|pixverse|nova-reel|stable-video|svd|muse-video|video-01|wan-?2|wan-video|t2v|i2v|s2v|v2v|text-to-video|image-to-video|video-gen|video-generation|video)(?:$|[/\-_.\s\d])",
        RegexOptions.IgnoreCase)]
    private static partial Regex VideoModelIdRegex();

    // Audio / Speech / TTS / STT / Realtime / Music generation models
    [GeneratedRegex(
        @"(?:^|[/\-_.\s])(?:tts|stt|asr|whisper|transcribe|transcription|cosyvoice|fish-speech|kokoro|elevenlabs|eleven_|speech-0[12]|speech-2|minimax-speech|chatterbox|nova-sonic|playht|cartesia|paraformer|sensevoice|funasr|deepgram|assemblyai|text-to-speech|speech-to-text|audio-preview|native-audio|gpt-audio|gpt-realtime|realtime|suno|udio|lyria|music-01|minimax-music|ace-step|mureka|diffrhythm|text-to-music)(?:$|[/\-_.\s\d])",
        RegexOptions.IgnoreCase)]
    private static partial Regex AudioSpeechMusicIdRegex();

    // Embedding, reranker, and moderation models
    [GeneratedRegex(
        @"(?:^|[/\-_.\s])(?:embedding|embeddings|embed|bge|m3e|multilingual-e5|e5-(?:small|base|large)|gte-(?:small|base|large|qwen|multilingual)|voyage|rerank|reranker|moderation|omni-moderation|text-moderation)(?:$|[/\-_.\s\d])",
        RegexOptions.IgnoreCase)]
    private static partial Regex EmbeddingRerankModerationIdRegex();

    // Localized (Chinese / English) explicit non-chat display labels
    [GeneratedRegex(
        @"语音合成|语音识别|语音转文字|文字转语音|声音克隆|配音|图像生成|文生图|图生图|生图|视频生成|文生视频|图生视频|音乐生成|向量模型|嵌入模型|重排模型|text[\s-]to[\s-](?:image|video|speech|music|audio)|speech[\s-]to[\s-]text",
        RegexOptions.IgnoreCase)]
    private static partial Regex NonChatDisplayNameRegex();
}
