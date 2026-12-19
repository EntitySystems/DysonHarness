namespace DysonHarness;

/// <summary>Known <see cref="DysonAppSettingEntity.Key"/> values.</summary>
public static class DysonAppSettingKeys
{
    /// <summary>
    /// Guid string of the fallback chat model slug used after the session provider
    /// exhausts inference retries (or on immediate 401/403). Empty / missing ⇒ disabled
    /// (fail the turn after retries). Unlike other role pickers, empty does <em>not</em>
    /// mean “use the session model”.
    /// </summary>
    public const string FallbackChatModelSlugId = "fallback_chat_model_slug_id";

    /// <summary>
    /// Reasoning-effort override for the fallback chat slug.
    /// Empty / missing ⇒ the slug’s <c>DefaultReasoningEffort</c>.
    /// </summary>
    public const string FallbackChatReasoningEffort = "fallback_chat_reasoning_effort";

    /// <summary>
    /// Guid string of the model slug used for web-search/fetch summarization.
    /// Empty / missing ⇒ use the session model.
    /// </summary>
    public const string WebSearchSummarizerModelSlugId = "web_search_summarizer_model_slug_id";

    /// <summary>
    /// Reasoning-effort override for the web-search summarizer slug.
    /// Empty / missing ⇒ the slug’s <c>DefaultReasoningEffort</c>.
    /// </summary>
    public const string WebSearchSummarizerReasoningEffort = "web_search_summarizer_reasoning_effort";

    /// <summary>
    /// Guid string of the model slug used for the UI /summarize turn summarizer worker.
    /// Empty / missing ⇒ use the session model.
    /// </summary>
    public const string TurnSummarizerModelSlugId = "turn_summarizer_model_slug_id";

    /// <summary>
    /// Reasoning-effort override for the turn summarizer slug.
    /// Empty / missing ⇒ the slug’s <c>DefaultReasoningEffort</c>.
    /// </summary>
    public const string TurnSummarizerReasoningEffort = "turn_summarizer_reasoning_effort";

    /// <summary>
    /// Guid string of the default model slug for Explore subagents when <c>StartSubagent.modelSlug</c> is omitted.
    /// Empty / missing ⇒ inherit the parent session model.
    /// </summary>
    public const string ExploreModelSlugId = "explore_model_slug_id";

    /// <summary>
    /// Reasoning-effort override for the Explore default slug.
    /// Empty / missing ⇒ the slug’s <c>DefaultReasoningEffort</c>.
    /// </summary>
    public const string ExploreReasoningEffort = "explore_reasoning_effort";

    /// <summary>
    /// Guid string of the default model slug for Drone subagents when <c>StartSubagent.modelSlug</c> is omitted.
    /// Empty / missing ⇒ inherit the parent session model.
    /// </summary>
    public const string DroneModelSlugId = "drone_model_slug_id";

    /// <summary>
    /// Reasoning-effort override for the Drone default slug.
    /// Empty / missing ⇒ the slug’s <c>DefaultReasoningEffort</c>.
    /// </summary>
    public const string DroneReasoningEffort = "drone_reasoning_effort";

    /// <summary>
    /// Guid string of the default model slug for Security Review subagents when <c>StartSubagent.modelSlug</c> is omitted.
    /// Empty / missing ⇒ inherit the parent session model.
    /// </summary>
    public const string SecurityReviewModelSlugId = "security_review_model_slug_id";

    /// <summary>
    /// Reasoning-effort override for the Security Review default slug.
    /// Empty / missing ⇒ the slug’s <c>DefaultReasoningEffort</c>.
    /// </summary>
    public const string SecurityReviewReasoningEffort = "security_review_reasoning_effort";

    /// <summary>
    /// Guid string of the default model slug for Bug Review subagents when <c>StartSubagent.modelSlug</c> is omitted.
    /// Empty / missing ⇒ inherit the parent session model.
    /// </summary>
    public const string BugReviewModelSlugId = "bug_review_model_slug_id";

    /// <summary>
    /// Reasoning-effort override for the Bug Review default slug.
    /// Empty / missing ⇒ the slug’s <c>DefaultReasoningEffort</c>.
    /// </summary>
    public const string BugReviewReasoningEffort = "bug_review_reasoning_effort";

    /// <summary>
    /// Guid string of the default model slug for Meta Agent Drone subagents when the spawning tool omits modelSlug.
    /// Empty / missing ⇒ inherit the parent session model.
    /// </summary>
    public const string MetaAgentDroneModelSlugId = "meta_agent_drone_model_slug_id";

    /// <summary>
    /// Reasoning-effort override for the Meta Agent Drone default slug.
    /// Empty / missing ⇒ the slug’s <c>DefaultReasoningEffort</c>.
    /// </summary>
    public const string MetaAgentDroneReasoningEffort = "meta_agent_drone_reasoning_effort";

    /// <summary>
    /// Guid string of the model slug for the voice sidecar. Empty / missing ⇒ unset; the sidecar keeps
    /// the Meta session's model.
    /// </summary>
    public const string MetaSidecarModelSlugId = "meta_sidecar_model_slug_id";

    /// <summary>
    /// Reasoning-effort override for the voice sidecar slug. Empty / missing ⇒ unset; the sidecar keeps
    /// the Meta session's model.
    /// </summary>
    public const string MetaSidecarReasoningEffort = "meta_sidecar_reasoning_effort";

    /// <summary>
    /// Guid string of the dedicated direct-OpenAI model slug used by <c>GenerateImage</c>.
    /// Empty, invalid, or unsupported ⇒ image generation is disabled; it never falls back to the chat model.
    /// </summary>
    public const string ImageGenerationModelSlugId = "image_generation_model_slug_id";

    /// <summary>
    /// Chat tools column width as a percent of the turn content row (e.g. "30").
    /// Empty / missing ⇒ default 30%.
    /// </summary>
    public const string ToolPanelWidthPercent = "tool_panel_width_percent";

    /// <summary>
    /// Right rail (files/git) open preference: <c>"true"</c> / <c>"false"</c>.
    /// Restored on desktop hydrate; narrow viewports still start closed (drawer UX)
    /// and re-apply this when returning to desktop. Missing ⇒ <c>true</c>.
    /// </summary>
    public const string UiRailOpen = "ui_rail_open";

    /// <summary>
    /// Left sidebar open preference: <c>"true"</c> / <c>"false"</c> (collapsed when false).
    /// Restored on AppShell hydrate. Missing ⇒ <c>true</c>.
    /// </summary>
    public const string UiSidebarOpen = "ui_sidebar_open";

    /// <summary>
    /// UI theme: <c>"dark"</c> / <c>"light"</c>. Source of truth for Settings → General.
    /// Missing ⇒ fall back to browser <c>localStorage</c> (<c>dyson-theme</c>), then dark.
    /// </summary>
    public const string UiTheme = "ui_theme";

    /// <summary>
    /// UI accent: <c>"blue"</c> / <c>"green"</c> / <c>"red"</c> / <c>"purple"</c> / <c>"amber"</c>.
    /// Missing ⇒ fall back to browser <c>localStorage</c> (<c>dyson-theme</c>), then blue.
    /// </summary>
    public const string UiAccent = "ui_accent";

    /// <summary>
    /// CalVer of an in-app update the user declined (e.g. <c>"2026.8.142"</c>).
    /// The updater prompts again only for a strictly newer release. Missing ⇒ nothing skipped.
    /// </summary>
    public const string UiUpdateSkippedVersion = "ui_update_skipped_version";

    /// <summary>
    /// Desktop chime when a root Meta Agent posts while the window is in the background: only <c>"false"</c> turns it off.
    /// Missing / anything else ⇒ on.
    /// </summary>
    public const string MetaChimeEnabled = "meta_chime_enabled";

    /// <summary>
    /// JSON agent-mode tool policy document — per-mode (and future per-model) tool denylists.
    /// Empty / missing ⇒ all tools enabled.
    /// </summary>
    public const string AgentModeToolPolicy = "agent_mode_tool_policy";

    /// <summary>
    /// Replay stored reasoning items for finished turns: <c>"true"</c> / <c>"false"</c>.
    /// Missing ⇒ <c>true</c>. Read at the start of each prompt turn. Meta Agent ignores it (always on).
    /// </summary>
    public const string PreserveReasoningTraces = "preserve_reasoning_traces";

    /// <summary>
    /// Experimental <c>DysonContextOptimizer</c> tool-history compaction: only <c>"true"</c> enables it.
    /// Missing / anything else ⇒ off (full tool history, cache-stable prefix). Read at the start of each
    /// prompt turn, all modes. Turns already compacted keep their compact form.
    /// </summary>
    public const string ToolHistoryCompaction = "tool_history_compaction";

    /// <summary>Remote Device Access LAN server: <c>"true"</c> enables it. Missing ⇒ off.</summary>
    public const string RemoteAccessEnabled = "remote_access_enabled";

    /// <summary>Remote Device Access listen port. Missing ⇒ 47100.</summary>
    public const string RemoteAccessPort = "remote_access_port";

    /// <summary>Remote Device Access display name (mDNS instance and <c>/api/remote/info</c>). Missing ⇒ machine name.</summary>
    public const string RemoteAccessDisplayName = "remote_access_display_name";

    /// <summary>Stable install id (GUID "D" string) advertised as TXT <c>id</c>. Created on first enable.</summary>
    public const string RemoteInstallId = "remote_install_id";

    /// <summary>
    /// Local CLIProxyAPI Bearer key for <c>/v1/*</c> (mirrored from
    /// <c>external/cliproxy/keys.json</c> when a managed provider connects).
    /// </summary>
    public const string CliProxyApiKey = "cliproxy_api_key";

    /// <summary>
    /// Local CLIProxyAPI management Bearer key for <c>/v0/management/*</c>.
    /// </summary>
    public const string CliProxyManagementKey = "cliproxy_management_key";

    /// <summary>Local CLIProxyAPI listen port (default 8317).</summary>
    public const string CliProxyPort = "cliproxy_port";

    /// <summary>
    /// Automatic code review after a root session finishes ReportSummary:
    /// <c>none</c> / <c>low</c> / <c>medium</c>. Persisted <c>high</c> is stale and
    /// non-actionable (UI shows it disabled). Missing ⇒ migrate from the obsolete
    /// <see cref="EndOfTaskAutoReview"/> / <see cref="SelfReviewIntensity"/> keys on
    /// first settings load or host resolve — see <see cref="DysonAutomaticCodeReviewSetting"/>.
    /// </summary>
    public const string AutomaticCodeReview = "automatic_code_review";

    /// <summary>
    /// Automatic code-review follow-up: <c>report_only</c> (default) or
    /// <c>automatically_fix</c>. Missing values migrate to <c>report_only</c>.
    /// </summary>
    public const string AutomaticCodeReviewAction = "automatic_code_review_action";

    /// <summary>
    /// Obsolete Boolean toggle (<c>"true"</c> / <c>"false"</c>). Readable for
    /// compatibility only — not the active engine behavior. Prefer
    /// <see cref="AutomaticCodeReview"/>.
    /// </summary>
    public const string EndOfTaskAutoReview = "end_of_task_auto_review";

    /// <summary>
    /// Obsolete intensity (<c>low</c> / <c>medium</c> / <c>high</c>). Readable for
    /// compatibility only — not the active engine behavior. Prefer
    /// <see cref="AutomaticCodeReview"/>.
    /// </summary>
    public const string SelfReviewIntensity = "self_review_intensity";

    /// <summary>
    /// JSON document for S3-compatible file storage credentials:
    /// <c>{"endpointUrl","accessKeyId","secretAccessKey"}</c>.
    /// Empty / missing ⇒ not configured. Empty/whitespace delete via <c>SetSettingAsync</c>.
    /// </summary>
    public const string FileStorageS3 = "file_storage_s3";

    /// <summary>
    /// Key prefix for native xAI/Grok OAuth credentials: <c>xai_grok_credential:&lt;guid&gt;</c>.
    /// One row per credential; <c>Value</c> is the plaintext JSON of <c>XaiCredential</c> (same plaintext-local
    /// stance as provider ApiKey / <see cref="FileStorageS3"/>). Looked up by credential handle
    /// (<c>IDysonXaiCredentialStore</c>), never by subject. Never log the value.
    /// </summary>
    public const string XaiGrokCredentialPrefix = "xai_grok_credential:";

    /// <summary>
    /// <c>"true"</c> once this subject accepted the native xAI/Grok sign-in notice (unofficial Grok CLI identity,
    /// plaintext token storage). Missing ⇒ Connect is refused until accepted.
    /// </summary>
    public const string XaiGrokConsentAccepted = "xai_grok_consent_accepted";

    /// <summary>
    /// Key prefix for native ChatGPT Codex OAuth credentials: <c>openai_codex_credential:&lt;guid&gt;</c>.
    /// One row per credential; <c>Value</c> is the plaintext JSON of <c>OpenAiCodexCredential</c> (same plaintext-local
    /// stance as provider ApiKey / <see cref="FileStorageS3"/>). Looked up by credential handle
    /// (<c>IDysonOpenAiCodexCredentialStore</c>), never by subject. Never log the value.
    /// </summary>
    public const string OpenAiCodexCredentialPrefix = "openai_codex_credential:";

    /// <summary>
    /// <c>"true"</c> once this subject accepted the native ChatGPT Codex sign-in notice (public Codex CLI client id,
    /// Codex CLI headers to chatgpt.com, plaintext token storage). Missing ⇒ Connect is refused until accepted.
    /// </summary>
    public const string OpenAiCodexConsentAccepted = "openai_codex_consent_accepted";

    /// <summary>Preferred speech-to-text <c>speech_models.RuntimeId</c>. Missing ⇒ the single installed Input row.</summary>
    public const string SpeechInputModelId = "speech_input_model_id";

    /// <summary>
    /// BCP-47 tag for speech-to-text. The installer writes <c>en-US</c> when this is missing and Nemotron is installed.
    /// </summary>
    public const string SpeechInputLanguage = "speech_input_language";

    /// <summary>
    /// The active text-to-speech <c>speech_models.RuntimeId</c> (Pocket TTS, Qwen3-TTS, or Chatterbox Turbo). Written by
    /// Settings → Voice and by the speech installer commit when missing. Set but not installed ⇒ synthesis error, no
    /// fallback. Missing ⇒ the single installed Output row.
    /// </summary>
    public const string SpeechOutputModelId = "speech_output_model_id";

    /// <summary>
    /// Default output <c>speech_voices.VoiceId</c> when synthesis gets no voice id; Train TTS model sets it to the new
    /// voice. Used only when it names a voice of the engine speaking; else Pocket ⇒ <c>alba</c>, Chatterbox ⇒
    /// <c>turbo</c>, Qwen ⇒ its newest voice.
    /// </summary>
    public const string SpeechOutputVoiceId = "speech_output_voice_id";

    /// <summary>
    /// Optional sentence spoken instead of the accept beep. Empty / missing ⇒ the beep.
    /// Empty/whitespace delete via <c>SetSettingAsync</c>. The clip is not stored in this value.
    /// </summary>
    public const string SpeechAcceptSentence = "speech_accept_sentence";

    /// <summary>
    /// Optional sentence played instead of the listen beep when a stored wake name matches.
    /// Empty / missing ⇒ the beep. Empty/whitespace delete via <c>SetSettingAsync</c>.
    /// The clip is not stored in this value.
    /// </summary>
    public const string SpeechListenSentence = "speech_listen_sentence";

    /// <summary>
    /// Selected microphone for Settings → Voice live recording. Value is <c>DysonAudioInputDevice.Id</c>
    /// (the NAudio device number on Windows). Missing ⇒ the first listed device. A saved id that is no longer
    /// listed is not swapped for another microphone.
    /// </summary>
    public const string SpeechInputDeviceId = "speech_input_device_id";

    /// <summary>
    /// CrispASR GGUF sidecar device: <c>cpu</c> or <c>gpu</c> (Vulkan runtime, <c>--gpu-backend vulkan</c>).
    /// Missing, blank, or any other value ⇒ CPU.
    /// </summary>
    public const string SpeechCrispDevice = "speech_crisp_device";

    /// <summary>
    /// Python speech torch: <c>rocm</c> selects AMD ROCm PyTorch in <c>torch-rocm/</c>. Missing, blank, or any other
    /// value is the CPU torch in <c>torch/</c>. <c>cuda</c> is not a stored value.
    /// </summary>
    public const string SpeechTorchDevice = "speech_torch_device";

    /// <summary>
    /// Low-latency is one job per sentence for Python Qwen, Chatterbox, Pocket, and Crisp GGUF TTS.
    /// Reliable, missing, blank, or any other value is one job of the full text.
    /// </summary>
    public const string SpeechResponseMode = "speech_response_mode";

    /// <summary>
    /// Whisper tiny/base runtime. Not <see cref="SpeechCrispDevice"/>. The installer writes
    /// <see cref="SpeechWhisperRuntimeCpu"/> when this key is missing and a Whisper row was installed.
    /// </summary>
    public const string SpeechWhisperRuntime = "speech_whisper_runtime";

    public const string SpeechWhisperRuntimeCpu = "cpu";

    public const string SpeechWhisperRuntimeVulkan = "vulkan";

    public const string SpeechWhisperRuntimeNpu = "npu";

    /// <summary>
    /// <paramref name="value"/> must be <c>cpu</c>, <c>vulkan</c>, or <c>npu</c> after trim.
    /// <c>gpu</c> is not Vulkan. Blank is not CPU.
    /// </summary>
    public static Result<string, string> ParseSpeechWhisperRuntime(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text is SpeechWhisperRuntimeCpu or SpeechWhisperRuntimeVulkan or SpeechWhisperRuntimeNpu)
            return Result<string, string>.AsValue(text);
        return Result<string, string>.AsError(
            "Whisper runtime must be cpu, vulkan, or npu. Choose it in Settings → Voice.");
    }

    /// <summary>
    /// Nemotron 3.5 (transcribe.cpp) device: <see cref="SpeechNemotronDeviceCpu"/> or
    /// <see cref="SpeechNemotronDeviceVulkan"/>. Missing or blank ⇒ Vulkan, which falls back to CPU
    /// when no Vulkan device registered (the pre-setting AUTO behaviour).
    /// </summary>
    public const string SpeechNemotronDevice = "speech_nemotron_device";

    public const string SpeechNemotronDeviceCpu = "cpu";

    public const string SpeechNemotronDeviceVulkan = "vulkan";

    /// <summary>
    /// <paramref name="value"/> after trim: blank ⇒ <c>vulkan</c>; <c>cpu</c> or <c>vulkan</c> ⇒ itself;
    /// anything else (including <c>gpu</c>) is an error.
    /// </summary>
    public static Result<string, string> ParseSpeechNemotronDevice(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0)
            return Result<string, string>.AsValue(SpeechNemotronDeviceVulkan);
        if (text is SpeechNemotronDeviceCpu or SpeechNemotronDeviceVulkan)
            return Result<string, string>.AsValue(text);
        return Result<string, string>.AsError(
            "Nemotron 3.5 device must be cpu or vulkan. Choose it in Settings → Voice.");
    }

    /// <summary>Voice input mode. Missing or unknown ⇒ <see cref="SpeechVoiceModeCallsign"/>.</summary>
    public const string SpeechVoiceMode = "speech_voice_mode";

    public const string SpeechVoiceModeCallsign = "callsign";

    public const string SpeechVoiceModeImmediate = "immediate";

    /// <summary>Push to talk. Older builds read this as callsign (lenient parse).</summary>
    public const string SpeechVoiceModePushToTalk = "ptt";

    /// <summary>Callsign pause in milliseconds. Default 3000. Lenient read: see <see cref="ParseSpeechPauseMs"/>.</summary>
    public const string SpeechCallsignPauseMs = "speech_callsign_pause_ms";

    /// <summary>Immediate pause in milliseconds. Default 2000. Lenient read: see <see cref="ParseSpeechPauseMs"/>.</summary>
    public const string SpeechImmediatePauseMs = "speech_immediate_pause_ms";

    /// <summary>
    /// Lenient. Missing, blank, or anything other than <see cref="SpeechVoiceModeImmediate"/>
    /// or <see cref="SpeechVoiceModePushToTalk"/> returns <see cref="SpeechVoiceModeCallsign"/>.
    /// A bad row must never block voice.
    /// </summary>
    public static Result<string, string> ParseSpeechVoiceMode(string? value)
    {
        var text = value?.Trim().ToLowerInvariant() ?? "";
        return Result<string, string>.AsValue(
            text is SpeechVoiceModeImmediate or SpeechVoiceModePushToTalk
                ? text
                : SpeechVoiceModeCallsign);
    }

    /// <summary><c>extensions.{id}.enabled</c>: <c>"true"</c> when the extension is globally enabled; absent = off.</summary>
    public static string ExtensionEnabled(string extensionId) => $"extensions.{extensionId}.enabled";

    /// <summary><c>extensions.{id}.settings</c>: compact JSON object of the extension's validated settings.</summary>
    public static string ExtensionSettings(string extensionId) => $"extensions.{extensionId}.settings";

    /// <summary>
    /// Lenient. A trimmed integer in 1000..10000 is returned. Missing, blank, non-numeric, or
    /// out of range returns <paramref name="fallback"/>. A bad row must never block voice.
    /// </summary>
    public static Result<int, string> ParseSpeechPauseMs(string? value, int fallback)
    {
        var text = value?.Trim() ?? "";
        if (int.TryParse(text, out var ms) && ms is >= 1000 and <= 10000)
            return Result<int, string>.AsValue(ms);
        return Result<int, string>.AsValue(fallback);
    }
}
