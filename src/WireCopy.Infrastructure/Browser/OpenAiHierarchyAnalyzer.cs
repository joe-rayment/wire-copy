// Licensed under the MIT License. See LICENSE in the repository root.

using System.ClientModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Chat;
using WireCopy.Application.Interfaces;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Configuration;
using WireCopy.Infrastructure.Documents;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Hierarchy / curated analyzer backed by OpenAI's Chat Completions API
/// (model defaults to <c>gpt-5-mini</c>). Replaces the previous Anthropic
/// implementation so the user only needs the single OpenAI key already
/// supplied for TTS.
///
/// <para>
/// Uses strict JSON-Schema response formatting where the SDK supports it
/// — eliminates the markdown-fence-stripping and JSON-retry loop the
/// Anthropic version relied on. We still keep a one-shot retry on
/// <see cref="JsonException"/> as a defensive net (the model can refuse,
/// emit a refusal stub, etc.).
/// </para>
/// </summary>
internal sealed class OpenAiHierarchyAnalyzer : IHierarchyAnalyzer
{
    /// <summary>Clamp: options offered per question (keeps the modal + token cost bounded).</summary>
    internal const int MaxOptionsPerQuestion = 6;

    /// <summary>Clamp: example link indices carried per option.</summary>
    internal const int MaxExampleIndicesPerOption = 5;

    private static readonly JsonSerializerOptions ParseOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly BinaryData PageHierarchySchema = BinaryData.FromString(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "sections": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "name": { "type": "string" },
                  "linkIndices": { "type": "array", "items": { "type": "integer" } },
                  "parentSelectors": { "type": "array", "items": { "type": "string" } },
                  "urlPatterns": { "type": "array", "items": { "type": "string" } },
                  "startCollapsed": { "type": "boolean" }
                },
                "required": ["name", "linkIndices", "parentSelectors", "urlPatterns", "startCollapsed"]
              }
            }
          },
          "required": ["sections"]
        }
        """);

    private static readonly BinaryData CuratedSchema = BinaryData.FromString(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "excluded": { "type": "array", "items": { "type": "integer" } },
            "stories": { "type": "array", "items": { "type": "integer" } },
            "sections": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "name": { "type": "string" },
                  "story_indices": { "type": "array", "items": { "type": "integer" } },
                  "start_collapsed": { "type": "boolean" }
                },
                "required": ["name", "story_indices", "start_collapsed"]
              }
            }
          },
          "required": ["excluded", "stories", "sections"]
        }
        """);

    // workspace-frpl.10 (B9b): single-label section classification for run-time recovery.
    private static readonly BinaryData SectionClassificationSchema = BinaryData.FromString(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "label": { "type": ["string", "null"] },
            "confidence": { "type": "number" }
          },
          "required": ["label", "confidence"]
        }
        """);

    private static readonly BinaryData SetupQuestionsSchema = BinaryData.FromString(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "proposed_pattern": {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "top_story": { "$ref": "#/$defs/option" },
                "tiers": { "type": "array", "items": { "$ref": "#/$defs/option" } },
                "exclude": { "type": "array", "items": { "$ref": "#/$defs/option" } }
              },
              "required": ["top_story", "tiers", "exclude"]
            },
            "questions": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "id": { "type": "string" },
                  "prompt": { "type": "string" },
                  "kind": { "type": "string", "enum": ["pick_main", "confirm_exclude", "confirm_order", "group_by"] },
                  "default_answer": { "type": "string" },
                  "options": { "type": "array", "items": { "$ref": "#/$defs/option" } }
                },
                "required": ["id", "prompt", "kind", "default_answer", "options"]
              }
            }
          },
          "required": ["proposed_pattern", "questions"],
          "$defs": {
            "option": {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "label": { "type": "string" },
                "example_link_indices": { "type": "array", "items": { "type": "integer" } }
              },
              "required": ["label", "example_link_indices"]
            }
          }
        }
        """);

    // workspace-zd96: the INDICES-ONLY infer schema. The model returns link
    // NUMBERS only (which links are stories, which section each is in, which are
    // ads/rails to exclude, which is the lead) — never CSS selectors or URL
    // patterns. SelectorDerivation turns the chosen indices into durable
    // identifiers in code (ParsePatternFromAnswers already derives when the model
    // omits them). This kills the reasoning-vs-output token contention that
    // starved the old selector-emitting call (workspace-i1lv) and removes the
    // run-to-run selector drift the medium-effort call was papering over.
    private static readonly BinaryData SetupPatternIndicesSchema = BinaryData.FromString(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "sections": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "name": { "type": "string" },
                  "story_indices": { "type": "array", "items": { "type": "integer" } },
                  "start_collapsed": { "type": "boolean" }
                },
                "required": ["name", "story_indices", "start_collapsed"]
              }
            },
            "exclude_indices": { "type": "array", "items": { "type": "integer" } },
            "confidence": { "type": "number" },
            "confirm_question": {
              "anyOf": [
                { "type": "null" },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "properties": {
                    "prompt": { "type": "string" },
                    "options": {
                      "type": "array",
                      "items": {
                        "type": "object",
                        "additionalProperties": false,
                        "properties": {
                          "label": { "type": "string" },
                          "parent_selector": { "type": "string" },
                          "url_pattern": { "type": "string" }
                        },
                        "required": ["label", "parent_selector", "url_pattern"]
                      }
                    }
                  },
                  "required": ["prompt", "options"]
                }
              ]
            }
          },
          "required": ["sections", "exclude_indices", "confidence", "confirm_question"]
        }
        """);

    // workspace-45ji.3: tiny schema for the OPTIONAL vision lead-tiebreak — one
    // integer (the index of the visually dominant candidate, or -1 to keep).
    private static readonly BinaryData LeadVerifySchema = BinaryData.FromString(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": { "lead_index": { "type": "integer" } },
          "required": ["lead_index"]
        }
        """);

    // workspace-q77e: model section names that mark a non-story rail (sponsor /
    // advertiser / promo / podcast / audio / event-calendar). These are excluded
    // wholesale, never rendered as a (even collapsed) section. Whole-word so a
    // real "Sports" or editorial section is not swept up.
    private static readonly Regex NonStoryRailName = new(
        @"\b(sponsor(ed|s)?|advertis\w*|promo(s|tion(al)?)?|podcasts?|audio|calendar)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly OpenAiHierarchyConfiguration _config;
    private readonly OpenAiTtsConfiguration _ttsConfig;
    private readonly IUserSettingsStore _settingsStore;
    private readonly ILogger<OpenAiHierarchyAnalyzer> _logger;
    private readonly ChatCompleter _chatCompleter;

    public OpenAiHierarchyAnalyzer(
        IOptions<OpenAiHierarchyConfiguration> config,
        IOptions<OpenAiTtsConfiguration> ttsConfig,
        IUserSettingsStore settingsStore,
        ILogger<OpenAiHierarchyAnalyzer> logger)
        : this(config, ttsConfig, settingsStore, logger, chatCompleter: null)
    {
    }

    /// <summary>
    /// Test seam: lets unit tests inject a fake completion delegate so the
    /// analyzer's prompt-building / response-parsing code can be exercised
    /// without an actual OpenAI round-trip.
    /// </summary>
    internal OpenAiHierarchyAnalyzer(
        IOptions<OpenAiHierarchyConfiguration> config,
        IOptions<OpenAiTtsConfiguration> ttsConfig,
        IUserSettingsStore settingsStore,
        ILogger<OpenAiHierarchyAnalyzer> logger,
        ChatCompleter? chatCompleter)
    {
        _config = config.Value;
        _ttsConfig = ttsConfig.Value;
        _settingsStore = settingsStore;
        _logger = logger;

        // workspace-r8on: the default completer resolves the (optional) local
        // endpoint at call time from the settings store, so the ChatCompleter
        // delegate signature stays as tests expect it.
        _chatCompleter = chatCompleter
            ?? ((apiKey, model, messages, options, ct) =>
                DefaultChatCompleterAsync(apiKey, model, messages, options, ct, LayoutEndpoint()));
    }

    /// <summary>
    /// Delegate signature for the chat-completion call. Returns the assistant
    /// message text. Tests substitute their own implementation.
    /// </summary>
    internal delegate Task<string> ChatCompleter(
        string apiKey,
        string model,
        IEnumerable<ChatMessage> messages,
        ChatCompletionOptions options,
        CancellationToken cancellationToken);

    /// <inheritdoc />
    // workspace-r8on: configured when an OpenAI key exists OR a local endpoint is set.
    public bool IsConfigured => LayoutEndpoint() is not null || !string.IsNullOrWhiteSpace(GetApiKey());

    /// <inheritdoc />
    public async Task<SiteHierarchyConfig> AnalyzePageHierarchyAsync(
        byte[] screenshot,
        List<LinkInfo> links,
        string pageUrl,
        string? promptSuffix = null,
        CancellationToken cancellationToken = default)
    {
        var apiKey = ResolveChatApiKey()
            ?? throw new InvalidOperationException(
                "OpenAI API key not configured. Open Setup from the launcher (press c) to configure.");

        var domain = HierarchyDomainKey.FromUrl(pageUrl);
        var systemPrompt = BuildHierarchySystemPrompt();
        var userPrompt = BuildHierarchyUserPrompt(links, pageUrl);
        if (!string.IsNullOrEmpty(promptSuffix))
        {
            userPrompt += "\n\n" + promptSuffix;
        }

        _logger.LogInformation(
            "Analyzing page hierarchy for {Url} ({LinkCount} links, {ScreenshotSize} bytes) via {Model}",
            pageUrl,
            links.Count,
            screenshot.Length,
            JudgeModel());

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var messages = BuildMessages(systemPrompt, userPrompt, screenshot);
                var options = BuildOptions(
                    schemaName: "site_hierarchy",
                    schema: PageHierarchySchema,
                    schemaDescription: "Visual link hierarchy detected for the page.");

                var responseText = await _chatCompleter(
                    apiKey, JudgeModel(), messages, options, cancellationToken).ConfigureAwait(false);

                var config = ParseHierarchyResponse(responseText, domain, pageUrl, JudgeModel());

                _logger.LogInformation(
                    "AI hierarchy analysis complete: {SectionCount} sections detected for {Domain}",
                    config.Sections.Count,
                    domain);

                return config;
            }
            catch (JsonException ex) when (attempt == 0)
            {
                _logger.LogWarning(
                    ex, "Malformed JSON in AI hierarchy response, retrying with stricter prompt");

                var sb = new StringBuilder(userPrompt);
                sb.AppendLine();
                sb.AppendLine();
                sb.Append("IMPORTANT: Your previous response was not valid JSON. ");
                sb.Append("Please respond with ONLY a JSON object matching the requested schema, no commentary.");
                userPrompt = sb.ToString();
            }
        }

        throw new InvalidOperationException("Failed to parse AI hierarchy response after retries");
    }

    /// <inheritdoc />
    public async Task<AiCuratedResult> AnalyzeCuratedAsync(
        byte[]? screenshot,
        List<LinkInfo> links,
        string pageUrl,
        string? userGuidance = null,
        string? reasoningEffortOverride = null,
        CancellationToken cancellationToken = default)
    {
        var apiKey = ResolveChatApiKey()
            ?? throw new InvalidOperationException(
                "OpenAI API key not configured. Open Setup from the launcher (press c) to configure.");

        var contentLinks = links
            .Where(l => l.Type == LinkType.Content)
            .ToList();

        var systemPrompt = BuildCuratedSystemPrompt(screenshot is { Length: > 0 });
        var userPrompt = BuildCuratedUserPrompt(contentLinks, pageUrl);

        // workspace-99ve: append user-supplied editorial guidance to the
        // user message so the analyzer steers toward the requested outcome
        // ("exclude opinion pieces", "put COVID first", etc.). Empty /
        // whitespace = no guidance, behave as before.
        if (!string.IsNullOrWhiteSpace(userGuidance))
        {
            var sb = new StringBuilder(userPrompt);
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("USER GUIDANCE — please weight this when ranking and excluding:");
            sb.AppendLine(userGuidance.Trim());
            userPrompt = sb.ToString();
        }

        _logger.LogInformation(
            "AI curated analysis for {Url} ({Count} content links, screenshot={HasShot}) via {Model}",
            pageUrl,
            contentLinks.Count,
            screenshot is { Length: > 0 },
            JudgeModel());

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var messages = BuildMessages(systemPrompt, userPrompt, screenshot);
                var options = BuildOptions(
                    schemaName: "ai_curated_layout",
                    schema: CuratedSchema,
                    schemaDescription: "Editorial split of links into excluded promos vs ranked stories.",
                    reasoningEffortOverride: reasoningEffortOverride);

                var responseText = await _chatCompleter(
                    apiKey, JudgeModel(), messages, options, cancellationToken).ConfigureAwait(false);

                return ParseCuratedResponse(responseText, contentLinks);
            }
            catch (JsonException ex) when (attempt == 0)
            {
                _logger.LogWarning(ex, "Malformed JSON in AI curated response, retrying");
                var sb = new StringBuilder(userPrompt);
                sb.Append("\n\nIMPORTANT: respond with ONLY the JSON object — no commentary.");
                userPrompt = sb.ToString();
            }
        }

        throw new InvalidOperationException("Failed to parse AI curated response after retries");
    }

    /// <inheritdoc />
    public async Task<SiteSetupProposal> ProposeSetupQuestionsAsync(
        byte[]? screenshot,
        List<LinkInfo> links,
        string pageUrl,
        CancellationToken cancellationToken = default)
    {
        var apiKey = ResolveChatApiKey()
            ?? throw new InvalidOperationException(
                "OpenAI API key not configured. Open Setup from the launcher (press c) to configure.");

        var contentLinks = links.Where(l => l.Type == LinkType.Content).ToList();
        var systemPrompt = BuildSetupQuestionsSystemPrompt(_config.MaxSetupQuestions, screenshot is { Length: > 0 });
        var userPrompt = BuildCuratedUserPrompt(contentLinks, pageUrl);

        // workspace-i1lv: the setup cap must cover reasoning + JSON on gpt-5-mini.
        var outputCap = Math.Max(EstimateSetupOutputTokens(_config.MaxSetupQuestions), _config.SetupMaxTokens);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var messages = BuildMessages(systemPrompt, userPrompt, screenshot);

                // workspace-45ji: options carry link INDICES only; code derives the
                // durable identifiers in ParseSetupQuestions. Cheap classification tier.
                var options = BuildOptions(
                    schemaName: "site_setup_questions",
                    schema: SetupQuestionsSchema,
                    schemaDescription: "A proposed layout + clarifying questions, referencing links by INDEX only.",
                    reasoningEffortOverride: _config.ReasoningEffort,
                    maxOutputTokensOverride: outputCap);

                var responseText = await _chatCompleter(
                    apiKey, JudgeModel(), messages, options, cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(responseText))
                {
                    throw new LayoutTruncationException(outputCap, null);
                }

                return ParseSetupQuestions(responseText, _config.MaxSetupQuestions, contentLinks);
            }
            catch (LayoutTruncationException ex) when (attempt == 0)
            {
                _logger.LogWarning(
                    "Setup-questions completion truncated at {Cap} tokens, retrying with a larger cap", ex.OutputTokenCap);
                outputCap = checked(outputCap * 2);
            }
            catch (JsonException ex) when (attempt == 0)
            {
                _logger.LogWarning(ex, "Malformed JSON in setup-questions response, retrying");
                userPrompt = new StringBuilder(userPrompt)
                    .Append("\n\nIMPORTANT: respond with ONLY the JSON object — no commentary.")
                    .ToString();
            }
        }

        throw new InvalidOperationException("Failed to parse setup-questions response after retries");
    }

    /// <inheritdoc />
    public async Task<InferredPattern> InferPatternFromAnswersAsync(
        byte[]? screenshot,
        List<LinkInfo> links,
        string pageUrl,
        SiteSetupProposal proposal,
        IReadOnlyList<SetupAnswer> answers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(answers);

        var apiKey = ResolveChatApiKey()
            ?? throw new InvalidOperationException(
                "OpenAI API key not configured. Open Setup from the launcher (press c) to configure.");

        var contentLinks = links.Where(l => l.Type == LinkType.Content).ToList();
        var systemPrompt = BuildInferPatternSystemPrompt(screenshot is { Length: > 0 });
        var userPrompt = BuildInferPatternUserPrompt(contentLinks, pageUrl, proposal, answers);

        // workspace-zd96: this call is now a JUDGE — it returns link INDICES only
        // (story vs exclude, grouped into sections, lead first); SelectorDerivation
        // turns them into durable identifiers in code (ParsePatternFromAnswers
        // derives from story_indices / exclude_indices when the model omits
        // selectors). Emitting no selectors makes the output tiny, so the
        // reasoning-vs-output token contention that starved the old medium-effort
        // selector-emitting call (workspace-i1lv) is gone — run at the cheap
        // classification tier (_config.ReasoningEffort, default minimal).
        var outputCap = _config.SetupMaxTokens;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var messages = BuildMessages(systemPrompt, userPrompt, screenshot);
                var options = BuildOptions(
                    schemaName: "site_pattern_indices",
                    schema: SetupPatternIndicesSchema,
                    schemaDescription: "Link INDICES only: the lead, story sections, and ads/rails to exclude.",
                    reasoningEffortOverride: _config.ReasoningEffort,
                    maxOutputTokensOverride: outputCap);

                var responseText = await _chatCompleter(
                    apiKey, JudgeModel(), messages, options, cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(responseText))
                {
                    throw new LayoutTruncationException(outputCap, null);
                }

                return ParsePatternFromAnswers(responseText, contentLinks, pageUrl, JudgeModel());
            }
            catch (LayoutTruncationException ex) when (attempt == 0)
            {
                _logger.LogWarning(
                    "Infer-pattern completion truncated at {Cap} tokens, retrying with a larger cap", ex.OutputTokenCap);
                outputCap = checked(outputCap * 2);
            }
            catch (JsonException ex) when (attempt == 0)
            {
                _logger.LogWarning(ex, "Malformed JSON in infer-pattern response, retrying");
                userPrompt = new StringBuilder(userPrompt)
                    .Append("\n\nIMPORTANT: respond with ONLY the JSON object — no commentary.")
                    .ToString();
            }
        }

        throw new InvalidOperationException("Failed to parse infer-pattern response after retries");
    }

    /// <inheritdoc />
    public async Task<InferredPattern> RefineLayoutAsync(
        byte[]? screenshot,
        List<LinkInfo> links,
        string pageUrl,
        SiteHierarchyConfig currentConfig,
        string instruction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentConfig);
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);

        var apiKey = ResolveChatApiKey()
            ?? throw new InvalidOperationException(
                "OpenAI API key not configured. Open Setup from the launcher (press c) to configure.");

        var contentLinks = links.Where(l => l.Type == LinkType.Content).ToList();
        var systemPrompt = BuildRefineSystemPrompt(screenshot is { Length: > 0 });
        var userPrompt = BuildRefineUserPrompt(contentLinks, pageUrl, currentConfig, instruction);

        _logger.LogInformation(
            "Refining layout for {Url} ({SectionCount} current sections) via {Model}: {Instruction}",
            pageUrl,
            currentConfig.Sections.Count,
            JudgeModel(),
            instruction.Length > 80 ? instruction[..80] : instruction);

        // workspace-i1lv: same reasoning-model headroom as infer-pattern.
        var outputCap = _config.SetupMaxTokens;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var messages = BuildMessages(systemPrompt, userPrompt, screenshot);

                // workspace-45ji: refine is a judge too — return the edited layout
                // as link INDICES; code re-derives durable selectors.
                var options = BuildOptions(
                    schemaName: "site_pattern_indices",
                    schema: SetupPatternIndicesSchema,
                    schemaDescription: "The current layout edited by exactly the user's change, as link INDICES.",
                    reasoningEffortOverride: _config.ReasoningEffort,
                    maxOutputTokensOverride: outputCap);

                var responseText = await _chatCompleter(
                    apiKey, JudgeModel(), messages, options, cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(responseText))
                {
                    throw new LayoutTruncationException(outputCap, null);
                }

                return ParsePatternFromAnswers(responseText, contentLinks, pageUrl, JudgeModel());
            }
            catch (LayoutTruncationException ex) when (attempt == 0)
            {
                _logger.LogWarning(
                    "Refine-layout completion truncated at {Cap} tokens, retrying with a larger cap", ex.OutputTokenCap);
                outputCap = checked(outputCap * 2);
            }
            catch (JsonException ex) when (attempt == 0)
            {
                _logger.LogWarning(ex, "Malformed JSON in refine-layout response, retrying");
                userPrompt = new StringBuilder(userPrompt)
                    .Append("\n\nIMPORTANT: respond with ONLY the JSON object — no commentary.")
                    .ToString();
            }
        }

        throw new InvalidOperationException("Failed to parse refine-layout response after retries");
    }

    /// <inheritdoc />
    public async Task<InferredPattern> InferPatternFromLabelsAsync(
        byte[]? screenshot,
        List<LinkInfo> links,
        string pageUrl,
        IReadOnlyList<UserLinkLabel> labels,
        SiteHierarchyConfig currentConfig,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(currentConfig);

        var apiKey = ResolveChatApiKey()
            ?? throw new InvalidOperationException(
                "OpenAI API key not configured. Open Setup from the launcher (press c) to configure.");

        var contentLinks = links.Where(l => l.Type == LinkType.Content).ToList();
        var systemPrompt = BuildLabelsSystemPrompt(screenshot is { Length: > 0 });
        var userPrompt = BuildLabelsUserPrompt(contentLinks, pageUrl, currentConfig, labels);

        _logger.LogInformation(
            "Generalizing {LabelCount} user label(s) for {Url} via {Model}",
            labels.Count,
            pageUrl,
            JudgeModel());

        // workspace-i1lv: same reasoning-model headroom as infer-pattern.
        var outputCap = _config.SetupMaxTokens;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var messages = BuildMessages(systemPrompt, userPrompt, screenshot);
                var options = BuildOptions(
                    schemaName: "site_pattern_indices",
                    schema: SetupPatternIndicesSchema,
                    schemaDescription: "A durable layout honoring every user label, as link INDICES.",
                    reasoningEffortOverride: _config.ReasoningEffort,
                    maxOutputTokensOverride: outputCap);

                var responseText = await _chatCompleter(
                    apiKey, JudgeModel(), messages, options, cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(responseText))
                {
                    throw new LayoutTruncationException(outputCap, null);
                }

                return ParsePatternFromAnswers(responseText, contentLinks, pageUrl, JudgeModel());
            }
            catch (LayoutTruncationException ex) when (attempt == 0)
            {
                _logger.LogWarning(
                    "Label-inference completion truncated at {Cap} tokens, retrying with a larger cap", ex.OutputTokenCap);
                outputCap = checked(outputCap * 2);
            }
            catch (JsonException ex) when (attempt == 0)
            {
                _logger.LogWarning(ex, "Malformed JSON in label-inference response, retrying");
                userPrompt = new StringBuilder(userPrompt)
                    .Append("\n\nIMPORTANT: respond with ONLY the JSON object — no commentary.")
                    .ToString();
            }
        }

        throw new InvalidOperationException("Failed to parse label-inference response after retries");
    }

    /// <inheritdoc />
    public async Task<SectionClassification> ClassifySectionAsync(
        IReadOnlyList<string> candidateLabels,
        string intent,
        CancellationToken cancellationToken = default)
    {
        if (candidateLabels is null || candidateLabels.Count == 0 || string.IsNullOrWhiteSpace(intent))
        {
            return SectionClassification.None;
        }

        var apiKey = ResolveChatApiKey()
            ?? throw new InvalidOperationException(
                "OpenAI API key not configured. Open Setup from the launcher (press c) to configure.");

        var systemPrompt =
            "You map a wanted news section to the section headings actually present on a page today. " +
            "Pick the SINGLE present heading that best matches the wanted section's meaning, or null if none does. " +
            "Return only the heading text exactly as given, plus a 0..1 confidence. Be conservative: " +
            "return null (or a low confidence) when the match is ambiguous or weak.";
        var sb = new StringBuilder();
        sb.AppendLine($"Wanted section: {intent.Trim()}");
        sb.AppendLine("Headings present today (choose exactly one or null):");
        foreach (var label in candidateLabels)
        {
            sb.AppendLine($"- {label}");
        }

        var messages = BuildMessages(systemPrompt, sb.ToString(), screenshot: null);
        var options = BuildOptions(
            schemaName: "section_classification",
            schema: SectionClassificationSchema,
            schemaDescription: "The single present heading that best matches the wanted section, with confidence.",
            reasoningEffortOverride: "minimal");

        var responseText = await _chatCompleter(
            apiKey, JudgeModel(), messages, options, cancellationToken).ConfigureAwait(false);

        return ParseSectionClassification(responseText, candidateLabels);
    }

    /// <inheritdoc />
    public async Task<int> VerifyLeadWithVisionAsync(
        byte[] screenshot,
        IReadOnlyList<LinkInfo> candidates,
        string pageUrl,
        CancellationToken cancellationToken = default)
    {
        if (screenshot is not { Length: > 0 } || candidates is null || candidates.Count < 2)
        {
            return -1;
        }

        var apiKey = ResolveChatApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return -1;
        }

        _logger.LogInformation("Vision lead-verify: judging {Count} candidate lead(s)", candidates.Count);

        var sb = new StringBuilder();
        sb.AppendLine("A SCREENSHOT of a news homepage is attached. Below are candidate LEAD stories,");
        sb.AppendLine("numbered from 0. Reply with the number of the ONE that is the VISUALLY DOMINANT");
        sb.AppendLine("lead — the largest / top-most headline on the page. If none is clearly dominant,");
        sb.AppendLine("reply -1. Judge by the SCREENSHOT, not the wording.");
        for (var i = 0; i < candidates.Count; i++)
        {
            var text = candidates[i].DisplayText ?? string.Empty;
            sb.AppendLine($"  [{i}] {(text.Length > 120 ? text[..120] : text)}");
        }

        try
        {
            var messages = BuildMessages(
                "You pick the single visually dominant lead story from a screenshot. Output only lead_index.",
                sb.ToString(),
                screenshot);
            var options = BuildOptions(
                schemaName: "lead_verify",
                schema: LeadVerifySchema,
                schemaDescription: "Index of the visually dominant lead candidate, or -1 to keep the current lead.",
                reasoningEffortOverride: _config.ReasoningEffort);

            var responseText = await _chatCompleter(
                apiKey, VerifyModel(), messages, options, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(responseText))
            {
                return -1;
            }

            var parsed = JsonSerializer.Deserialize<LeadVerifyResponse>(StripOptionalFences(responseText), ParseOptions);
            var idx = parsed?.LeadIndex ?? -1;
            return idx >= 0 && idx < candidates.Count ? idx : -1;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Vision lead-verify failed; keeping the deterministic lead");
            return -1;
        }
    }

    /// <summary>
    /// workspace-frpl.10: parses the classify response and CLAMPS it — the label
    /// must be one of the offered candidates (case-insensitive) or it is treated as
    /// "no match" (guards against a hallucinated heading), and confidence is clamped
    /// to [0,1]. The recovery tier then applies its own confidence gate + self-test.
    /// </summary>
    internal static SectionClassification ParseSectionClassification(
        string responseText, IReadOnlyList<string> candidateLabels)
    {
        var jsonText = StripOptionalFences(responseText);
        var parsed = JsonSerializer.Deserialize<SectionClassificationResponse>(jsonText, ParseOptions)
            ?? throw new JsonException("Failed to deserialize section-classification response");

        if (string.IsNullOrWhiteSpace(parsed.Label))
        {
            return SectionClassification.None;
        }

        var match = candidateLabels.FirstOrDefault(
            c => string.Equals(c, parsed.Label, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return SectionClassification.None; // hallucinated label not in the offered set
        }

        return new SectionClassification
        {
            CandidateLabel = match,
            Confidence = Math.Clamp(parsed.Confidence, 0.0, 1.0),
        };
    }

    /// <summary>
    /// workspace-5oe9.7: a generous output-token budget for the proposal call,
    /// scaled to the question cap. Always at least the configured MaxTokens.
    /// </summary>
    internal static int EstimateSetupOutputTokens(int maxQuestions)
    {
        // proposed_pattern (~400) + maxQuestions * (MaxOptionsPerQuestion options
        // * ~60 tokens each + ~80 framing).
        var perQuestion = (MaxOptionsPerQuestion * 60) + 80;
        return 400 + (Math.Max(1, maxQuestions) * perQuestion);
    }

    /// <summary>
    /// workspace-6yb7.2: majority-external content links mark an aggregator page;
    /// drives the aggregator note in the prompt. Shares the LinkExtractor
    /// promotion thresholds so the two verdicts cannot drift (the population
    /// differs — content links here vs story-shaped links there — but the
    /// count floor and external-share bar are one definition).
    /// </summary>
    internal static bool IsAggregatorLinkSet(List<LinkInfo> contentLinks) =>
        contentLinks.Count >= LinkExtractor.AggregatorMinStoryLinks &&
        (double)contentLinks.Count(l => l.IsExternal) / contentLinks.Count >= LinkExtractor.AggregatorExternalShare;

    /// <summary>
    /// workspace-romy.4: the shared visual-hierarchy instruction block. The
    /// prompts previously never mentioned the attached image, so even when a
    /// screenshot made it into the message the model had no reason to ground
    /// its ranking in what the page LOOKS like — the techmeme failure mode
    /// (promo rail above the river) in one sentence.
    /// </summary>
    internal static string VisionGuidance(bool hasScreenshot)
    {
        var sb = new StringBuilder();
        if (hasScreenshot)
        {
            sb.AppendLine("A SCREENSHOT of the page is attached — treat it as ground truth for");
            sb.AppendLine("visual hierarchy. The lead stories are the large-type items in the main");
            sb.AppendLine("column near the top — a flat aggregator may have several co-equal ones");
            sb.AppendLine("rather than one hero. Sponsor posts, event calendars, job boards, and");
            sb.AppendLine("other promo slots sit in narrow side rails or visually separate boxes");
            sb.AppendLine("even when their markup mimics stories — they must NEVER lead the");
            sb.AppendLine("layout or sit above real stories. If the screenshot carries small");
            sb.AppendLine("numbered badges, each badge is the index of that link in the list.");
        }

        sb.AppendLine("Links may carry a `vis:` line — measured page geometry (x/y document");
        sb.AppendLine("position, width x height, font size with 'b' for bold, above-fold).");
        sb.AppendLine("Use it to separate the main column (wide, large type, small x) from");
        sb.AppendLine("rails (narrow, small type, large x) and to find the lead. Links with");
        sb.AppendLine("`flag=sponsor` matched ad/sponsor heuristics: exclude them or rank them");
        sb.Append("last, and prefer excluding their whole container by parent selector.");
        return sb.ToString();
    }

    private static string BuildHierarchySystemPrompt()
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are analyzing webpage screenshots for a terminal-based news reader.");
        sb.AppendLine("Group the content links provided in the user message by visual section, ordered by editorial prominence.");
        sb.AppendLine();
        sb.AppendLine("Identify the REPEATING story unit and group its instances into sections. Some");
        sb.AppendLine("homepages have one dominant story, but many — especially aggregators — are a set");
        sb.AppendLine("of CO-EQUAL story clusters with no single lead; do not invent a hero when the page");
        sb.AppendLine("is flat. Order sections by editorial prominence:");
        sb.AppendLine("- The most prominent story group first (a genuine lead when one dominates, else");
        sb.AppendLine("  the first co-equal cluster of stories)");
        sb.AppendLine("- Further co-equal / secondary story groups (opinion, trending, other clusters)");
        sb.AppendLine("- Below-fold or sidebar story groups last (least prominent)");
        sb.AppendLine();
        sb.AppendLine("Each section should contain ONLY article/story links. Exclude navigation, ads, newsletter signups, and utility links.");
        sb.AppendLine();
        sb.AppendLine("For each section provide:");
        sb.AppendLine("- name: Short descriptive name (e.g., \"Lead Stories\", \"Opinion\", \"Trending\")");
        sb.AppendLine("- linkIndices: Indices of links in this section");
        sb.AppendLine("- parentSelectors: Common CSS parent selectors from the parent field");
        sb.AppendLine("- urlPatterns: URL path patterns shared by links (e.g., \"/opinion/\")");
        sb.AppendLine("- startCollapsed: true for less prominent sections (sidebar, below fold)");
        sb.AppendLine();
        sb.Append("Return a JSON object with a single \"sections\" array conforming to the response schema.");
        return sb.ToString();
    }

    private static string BuildHierarchyUserPrompt(List<LinkInfo> links, string pageUrl)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Page URL: {pageUrl}");
        sb.AppendLine();
        sb.AppendLine("Content links extracted from the page (index, text, URL, CSS parent):");
        sb.AppendLine();

        var contentLinks = links
            .Select((link, index) => (link, index))
            .Where(pair => pair.link.Type == LinkType.Content);

        foreach (var (link, index) in contentLinks)
        {
            sb.AppendLine($"[{index}] \"{link.DisplayText}\" -> {link.Url}");
            if (!string.IsNullOrEmpty(link.ParentSelector))
            {
                sb.AppendLine($"    parent: {link.ParentSelector}");
            }
        }

        return sb.ToString();
    }

    private static string BuildCuratedSystemPrompt(bool hasScreenshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are curating a news homepage's links for a terminal-based reader.");
        sb.AppendLine(VisionGuidance(hasScreenshot));
        sb.AppendLine();
        sb.AppendLine("Each link is given with a `score` (0-100) — an upstream estimate of");
        sb.AppendLine("visual/editorial prominence (higher = larger/more featured on the page)");
        sb.AppendLine("— and a `sect` (the nearest section heading above the link, or '-' when");
        sb.AppendLine("none). Use `score`, `sect`, the link text, the URL path, the parent CSS");
        sb.AppendLine("selector, and the screenshot together to judge prominence.");
        sb.AppendLine();
        sb.AppendLine("Do TWO things:");
        sb.AppendLine();
        sb.AppendLine("1. EXCLUDE: identify links that are NOT individual news stories. Return");
        sb.AppendLine("   their numeric indices in `excluded`. Typical non-editorial links on a");
        sb.AppendLine("   homepage include:");
        sb.AppendLine("     - \"Subscribe\" / newsletter / account / sign-in / app-download CTAs");
        sb.AppendLine("     - section index/hub pages (e.g. a bare \"/opinion\" or \"/sports\" link)");
        sb.AppendLine("     - author/byline pages and tag/topic landing pages");
        sb.AppendLine("     - /video/ or podcast hub links, live-blog index shells");
        sb.AppendLine("     - podcast EPISODES and 'featured podcasts' / audio-player rails (these are");
        sb.AppendLine("       not news stories even when each row links somewhere)");
        sb.AppendLine("     - social, share, login, and other navigation/utility links");
        sb.AppendLine("     - sponsor posts / advertiser slots, and tertiary site chrome such as");
        sb.AppendLine("       a parent-company link, 'about', leaderboards, or event calendars");
        sb.AppendLine("   A real homepage usually contains a NON-TRIVIAL share of such links —");
        sb.AppendLine("   expect to exclude several. Be aggressive: if it is not a specific");
        sb.AppendLine("   story, it goes in `excluded`. But do NOT invent exclusions for links");
        sb.AppendLine("   that ARE stories just to pad the list.");
        sb.AppendLine();
        sb.AppendLine("2. RANK: of the REMAINING links (the actual stories), order them by");
        sb.AppendLine("   editorial prominence. Lead with the most prominent stories — a genuine");
        sb.AppendLine("   single lead when one dominates, otherwise the top cluster of co-equal");
        sb.AppendLine("   stories — then further story groups, then secondary, then sidebar. Prefer");
        sb.AppendLine("   higher-`score` items near the top. Return indices in `stories`. This ordering should");
        sb.AppendLine("   reflect a human editor's front page — it will usually DIFFER from the");
        sb.AppendLine("   raw input order.");
        sb.AppendLine();
        sb.AppendLine("3. (optional) propose named SECTIONS that group the stories. Return an");
        sb.AppendLine("   empty array when no useful grouping exists.");
        sb.AppendLine();
        sb.AppendLine("Every numeric index MUST be a valid index from the supplied list.");
        sb.Append("`excluded` and `stories` together MUST cover every index exactly once.");
        return sb.ToString();
    }

    private static string BuildCuratedUserPrompt(List<LinkInfo> contentLinks, string pageUrl)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Page URL: {pageUrl}");
        sb.AppendLine();
        sb.AppendLine("Content links extracted from the page (numbered for reference;");
        sb.AppendLine("same-site URLs shown as path only; off-site links keep their host —");
        sb.AppendLine("on aggregator pages the host itself is signal):");
        sb.AppendLine();
        for (int i = 0; i < contentLinks.Count; i++)
        {
            var link = contentLinks[i];
            var sect = string.IsNullOrWhiteSpace(link.SectionTitle) ? "-" : link.SectionTitle;
            sb.AppendLine(
                $"[{i}] score={link.ImportanceScore}{FormatLinkFlags(link)} sect=\"{sect}\" \"{link.DisplayText}\" -> {FormatLinkUrl(link)}");
            if (!string.IsNullOrEmpty(link.ParentSelector))
            {
                sb.AppendLine($"    parent: {link.ParentSelector}");
            }

            // workspace-romy.2: measured geometry — the durable prominence
            // signal (a wide 18px main-column headline vs a narrow 12px rail
            // item). Omitted when the page was fetched without a browser.
            if (link.Geometry is { } g)
            {
                var bold = g.IsBold ? "b" : string.Empty;
                var fold = g.AboveFold ? " above-fold" : string.Empty;
                sb.AppendLine($"    vis: x={g.X} y={g.Y} {g.Width}x{g.Height} font={g.FontSize}{bold}{fold}");
            }
        }

        if (IsAggregatorLinkSet(contentLinks))
        {
            sb.AppendLine();
            sb.AppendLine("NOTE: most stories on this page link to OTHER sites — this is an");
            sb.AppendLine("AGGREGATOR (like Techmeme or Hacker News). The external story links ARE");
            sb.AppendLine("the content. Because story URLs span many domains, shared URL path");
            sb.AppendLine("patterns will NOT generalize here — identify sections by parent CSS");
            sb.AppendLine("selector instead, and leave url_pattern/url_patterns empty.");
        }

        return sb.ToString();
    }

    /// <summary>
    /// workspace-romy.4: inline flags after the score. flag=sponsor marks links
    /// whose text/container matched the ad/sponsor heuristics — kept in the
    /// list (instead of silently dropped) precisely so the model can demote or
    /// exclude the whole slot by its durable selector.
    /// </summary>
    private static string FormatLinkFlags(LinkInfo link) =>
        link.IsSponsored ? " flag=sponsor" : string.Empty;

    /// <summary>
    /// Same-site links render as path-only (saves tokens, surfaces path patterns);
    /// off-site links keep their host — on an aggregator the host IS the story's
    /// identity and a bare path like '/2024/06/post' would be meaningless.
    /// </summary>
    private static string FormatLinkUrl(LinkInfo link)
    {
        if (!link.IsExternal)
        {
            return ToPathOnly(link.Url);
        }

        return Uri.TryCreate(link.Url, UriKind.Absolute, out var uri)
            ? uri.Host + uri.PathAndQuery
            : link.Url;
    }

    /// <summary>
    /// workspace-5oe9.4: strips scheme + host from an absolute URL, leaving the
    /// path (and query). Saves prompt tokens and surfaces the path patterns the
    /// model uses to spot section hubs. Returns the input unchanged when it is
    /// not an absolute URL.
    /// </summary>
    private static string ToPathOnly(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.PathAndQuery
            : url;
    }

    private static string BuildSetupQuestionsSystemPrompt(int maxQuestions, bool hasScreenshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are setting up a news homepage for a terminal reader by inferring a REUSABLE pattern.");
        sb.AppendLine("Each link has a score (0-100 prominence), a sect (nearest heading or '-'), text, and a path-only URL.");
        sb.AppendLine(VisionGuidance(hasScreenshot));
        sb.AppendLine();
        sb.AppendLine("Return TWO things:");
        sb.AppendLine();
        sb.AppendLine("1. proposed_pattern: your best initial reading —");
        sb.AppendLine("   - top_story: ONE representative story of the main repeating unit — a seed");
        sb.AppendLine("     the app extrapolates across its siblings, NOT necessarily the single most");
        sb.AppendLine("     important item. On a flat aggregator, any story in the top cluster serves;");
        sb.AppendLine("   - tiers: the remaining CO-EQUAL or secondary story groups (most prominent");
        sb.AppendLine("     first) — aggregator clusters are co-equal sections, not one lead + one feed;");
        sb.AppendLine("   - exclude: links that are NOT stories (subscribe/newsletter CTAs, section");
        sb.AppendLine("     hub/index pages, author/tag pages, video hubs, sign-in, social/nav,");
        sb.AppendLine("     sponsor/advertiser slots, podcast episodes and 'featured podcasts' /");
        sb.AppendLine("     audio-player rails, and event-calendar / job-board boxes).");
        sb.AppendLine("   For EVERY option, fill example_link_indices with the link NUMBERS it refers");
        sb.AppendLine("   to — that is the ONLY identifier you provide. Do NOT emit CSS selectors or");
        sb.AppendLine("   URL patterns; the app derives a durable, reusable identifier from those links");
        sb.AppendLine("   in code. Aggregator clusters (a lead headline plus related coverage/discussion");
        sb.AppendLine("   sublinks) map naturally to tiers: leads in a top tier, secondary coverage in a");
        sb.AppendLine("   lower (or excluded) tier.");
        sb.AppendLine();
        sb.AppendLine($"2. questions: AT MOST {maxQuestions}, and ONLY where a concrete choice would");
        sb.AppendLine("   change what the READER sees. By far the most useful question on a real");
        sb.AppendLine("   homepage is confirm_exclude: surface a SUSPECTED ad / sponsor / promo /");
        sb.AppendLine("   podcast-or-events rail and ask 'hide this, or keep it?'. Ads are often");
        sb.AppendLine("   CAMOUFLAGED as stories — a sponsor post styled exactly like a headline,");
        sb.AppendLine("   sitting inside the news markup; when you suspect one, ASK rather than");
        sb.AppendLine("   silently keep OR silently drop it. AVOID purely structural questions (which");
        sb.AppendLine("   container, which is THE single lead): the user curates the result directly");
        sb.AppendLine("   in the preview — they can drop any row and its ad-siblings with one key —");
        sb.AppendLine("   so structural questions rarely earn a card. A question must DISCRIMINATE:");
        sb.AppendLine("   each answer produces a materially different layout, and every option MUST");
        sb.AppendLine("   list the example_link_indices of the real links it points at (a hide-or-keep");
        sb.AppendLine("   pair may reference the same links). Never ask 'does this look right?', never");
        sb.AppendLine("   a lone yes/no. Set default_answer to your best guess. Kinds: confirm_exclude");
        sb.AppendLine("   (hide an ad/rail group — PREFER THIS), pick_main, confirm_order, group_by.");
        sb.AppendLine();
        sb.Append("If the layout is obvious, return an EMPTY questions array — that is the best "
            + "outcome; the user removes any ads/rails you missed in the preview.");
        return sb.ToString();
    }

    private static string BuildInferPatternSystemPrompt(bool hasScreenshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are the JUDGE for a reusable homepage layout. Work ONLY with the numbered");
        sb.AppendLine("link list below — return link INDEX NUMBERS, never CSS selectors or URLs. The");
        sb.AppendLine("app turns your chosen indices into durable identifiers itself.");
        sb.AppendLine(VisionGuidance(hasScreenshot));
        sb.AppendLine();
        sb.AppendLine("Group the STORY links into sections (most prominent first):");
        sb.AppendLine("- name: short neutral label. The first section leads with the most prominent");
        sb.AppendLine("  stories — it may be a single dominant lead OR the top cluster of co-equal");
        sb.AppendLine("  stories; do NOT force it down to one index when the page is flat;");
        sb.AppendLine("- story_indices: the link numbers that belong in this section;");
        sb.AppendLine("- start_collapsed: true for lower-priority STORY sections (real stories that");
        sb.AppendLine("  belong below the fold) — NOT a way to bury non-stories.");
        sb.AppendLine();
        sb.AppendLine("CRITICAL: sponsor/advertiser posts, podcast or audio rails, event-calendar /");
        sb.AppendLine("job-board boxes, nav/utility links and tertiary chrome (e.g. a parent-company");
        sb.AppendLine("link) are NOT sections — not even collapsed ones. Put their link numbers in");
        sb.AppendLine("exclude_indices so they vanish; never emit a section named 'Sponsors',");
        sb.AppendLine("'Podcasts', 'Promos', 'Events', etc. A reader wants stories only.");
        sb.AppendLine();
        sb.AppendLine("LOOK AT THE SCREENSHOT to decide story vs ad/rail — it is a PRIMARY signal,");
        sb.AppendLine("not just a lead tiebreak. Ads / sponsor posts / promos are VISUALLY OBVIOUS:");
        sb.AppendLine("they sit in labelled 'Sponsor Posts' / 'Advertisement' boxes, narrow side");
        sb.AppendLine("rails, or a separate column — EVEN WHEN their markup mimics a headline (a");
        sb.AppendLine("sponsor post styled exactly like a story). Exclude them by index. The `sect`");
        sb.AppendLine("heading corroborates: a link whose sect is 'Sponsor Posts', 'Featured");
        sb.AppendLine("Podcasts', 'Upcoming Tech Events', a 'Sponsor'/'Advertisement' label, etc. is a");
        sb.AppendLine("rail — exclude it. Column geometry corroborates too: the main story river is");
        sb.AppendLine("the WIDE, large-font, low-x column; narrow high-x side columns are rails. Use");
        sb.AppendLine("ImportanceScore/vis as corroboration, not the sole authority — a messy");
        sb.AppendLine("aggregator's DOM lies, the rendered page does not. Honour the user's answers.");
        sb.AppendLine();
        sb.AppendLine("Also return `confidence` (0..1, how sure you are this matches the page's");
        sb.AppendLine("editorial hierarchy) and `confirm_question`: null when confident, or ONE");
        sb.AppendLine("targeted question (e.g. 'Which container holds the story headlines?') with 2-4 options");
        sb.AppendLine("when genuinely torn. Each option needs a label plus a durable parent_selector");
        sb.AppendLine("and/or url_pattern pointing at real elements. The user can ignore the question");
        sb.Append("and save as-is, so never gate the layout on it.");
        return sb.ToString();
    }

    private static string BuildInferPatternUserPrompt(
        List<LinkInfo> contentLinks,
        string pageUrl,
        SiteSetupProposal proposal,
        IReadOnlyList<SetupAnswer> answers)
    {
        var sb = new StringBuilder();
        sb.Append(BuildCuratedUserPrompt(contentLinks, pageUrl));
        sb.AppendLine();

        // workspace-t1ok.7: the first shot now runs with an EMPTY proposal (the
        // question round is gone) — only emit the proposal block when there is
        // actually a prior pattern to recall, so the model isn't shown a
        // dangling empty header.
        var hasProposal = proposal.ProposedPattern.TopStory != null
            || proposal.ProposedPattern.Tiers.Count > 0
            || proposal.ProposedPattern.Exclude.Count > 0;
        if (hasProposal)
        {
            sb.AppendLine("Your proposed pattern was:");
            if (proposal.ProposedPattern.TopStory is { } top)
            {
                sb.AppendLine($"  top_story: {DescribeOption(top)}");
            }

            foreach (var tier in proposal.ProposedPattern.Tiers)
            {
                sb.AppendLine($"  tier: {DescribeOption(tier)}");
            }

            foreach (var ex in proposal.ProposedPattern.Exclude)
            {
                sb.AppendLine($"  exclude: {DescribeOption(ex)}");
            }

            sb.AppendLine();
        }

        var byId = proposal.Questions.ToDictionary(q => q.Id, q => q, StringComparer.Ordinal);
        var qaAnswers = answers.Where(a => !string.Equals(a.QuestionId, "adjustment", StringComparison.Ordinal)).ToList();
        var userInstructions = answers
            .Where(a => string.Equals(a.QuestionId, "adjustment", StringComparison.Ordinal))
            .ToList();

        if (qaAnswers.Count > 0)
        {
            sb.AppendLine("The user answered your questions as follows:");
            foreach (var answer in qaAnswers)
            {
                var promptText = byId.TryGetValue(answer.QuestionId, out var q) ? q.Prompt : answer.QuestionId;
                sb.AppendLine($"  Q: {promptText}");
                sb.AppendLine($"  A: {answer.Answer}");
            }

            sb.AppendLine();
        }

        if (userInstructions.Count > 0)
        {
            // workspace-q77e: the user's free-text steering is a DIRECT command,
            // not just another answer. Surfacing it as a buried 'Q: adjustment'
            // line let a weak model under-weight it; promote it to the
            // highest-priority directive so the revised pattern actually obeys
            // (drop/keep the named things, re-order, change the lead).
            sb.AppendLine("DIRECT USER INSTRUCTION(S) — HIGHEST PRIORITY. The user typed these to change");
            sb.AppendLine("the layout. Revise the pattern to satisfy them even when that overrides your");
            sb.AppendLine("earlier proposal or the answers above — e.g. add the named things to");
            sb.AppendLine("exclude_selectors/exclude_indices, drop a section, or re-order/re-pick the lead:");
            foreach (var instruction in userInstructions)
            {
                sb.AppendLine($"  • {instruction.Answer}");
            }

            sb.AppendLine();
        }

        sb.Append("Produce the final durable pattern, honouring the user's input above.");
        return sb.ToString();
    }

    /// <summary>
    /// workspace-q77e: the refine prompt EDITS an already-approved layout. Its
    /// whole job is to change exactly what the user asked and leave the rest
    /// byte-for-byte the same, so refinement is incremental, not a fresh guess.
    /// </summary>
    private static string BuildRefineSystemPrompt(bool hasScreenshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are EDITING a homepage layout the user already approved — not building one from scratch.");
        sb.AppendLine("Work in link INDEX NUMBERS only — never CSS selectors or URLs; the app derives those itself.");
        sb.AppendLine(VisionGuidance(hasScreenshot));
        sb.AppendLine();
        sb.AppendLine("You are given the CURRENT layout (sections in order, each listing the link NUMBERS it");
        sb.AppendLine("contains + start_collapsed, plus the excluded link numbers) and ONE change the user typed.");
        sb.AppendLine("Apply the SMALLEST edit that satisfies that change and KEEP EVERYTHING ELSE IDENTICAL:");
        sb.AppendLine("- echo every untouched section's `name` field BYTE-FOR-BYTE from the current layout");
        sb.AppendLine("  (do not reword, shorten, or 'improve' a name you weren't asked to change), and copy");
        sb.AppendLine("  its order, story_indices and start_collapsed EXACTLY — never reorder, re-pick or");
        sb.AppendLine("  drop a section the change didn't mention;");
        sb.AppendLine("- keep the existing exclude_indices, only adding/removing the ones the change requires;");
        sb.AppendLine("- never throw away stories that are currently shown unless the user asked to hide them.");
        sb.AppendLine();
        sb.AppendLine("Return the FULL edited layout as indices: every section's name + story_indices +");
        sb.AppendLine("start_collapsed, and exclude_indices. Sponsor/advert/promo, podcast/audio, and");
        sb.AppendLine("event-calendar rails go in exclude_indices, never a section. Set start_collapsed only");
        sb.AppendLine("for lower-priority STORY sections.");
        sb.AppendLine();
        sb.AppendLine("Set `confidence` and leave `confirm_question` null unless the change is genuinely");
        sb.Append("ambiguous (then ONE short question with durable options).");
        return sb.ToString();
    }

    private static string BuildRefineUserPrompt(
        List<LinkInfo> contentLinks, string pageUrl, SiteHierarchyConfig currentConfig, string instruction)
    {
        var sb = new StringBuilder();
        sb.Append(BuildCuratedUserPrompt(contentLinks, pageUrl));
        sb.AppendLine();
        sb.AppendLine("CURRENT LAYOUT (the user approved this — preserve it except for the change below):");
        if (currentConfig.Sections.Count == 0)
        {
            sb.AppendLine("  (no sections yet)");
        }

        // workspace-45ji: describe the current layout as link INDEX membership (the
        // model now edits index lists, not selectors). Each section shows which
        // numbered links it currently matches.
        List<int> MembersOf(HierarchySection sec) => Enumerable.Range(0, contentLinks.Count)
            .Where(idx => NavigationTreeBuilder.MatchesSection(contentLinks[idx], sec))
            .ToList();

        for (int i = 0; i < currentConfig.Sections.Count; i++)
        {
            var s = currentConfig.Sections[i];
            var collapsed = s.StartCollapsed ? " (collapsed)" : string.Empty;
            sb.AppendLine($"  section {i + 1}: \"{s.Name}\"{collapsed} — links [{string.Join(", ", MembersOf(s))}]");
        }

        var excludedIndices = Enumerable.Range(0, contentLinks.Count)
            .Where(idx => currentConfig.ExcludeSelectors.Any(x => contentLinks[idx].ParentSelector?.Contains(x, StringComparison.OrdinalIgnoreCase) ?? false)
                || currentConfig.ExcludeUrlPatterns.Any(p => contentLinks[idx].Url.Contains(p, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (excludedIndices.Count > 0)
        {
            sb.AppendLine($"  excluded links [{string.Join(", ", excludedIndices)}]");
        }

        // workspace-t1ok.8: the user's hand labels and previously applied
        // instructions are standing constraints — a NEW change must never undo
        // them. (The app also re-applies the label rules in code after the
        // parse; this block keeps the model from fighting that enforcement.)
        if (currentConfig.UserLabels.Count > 0)
        {
            var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < contentLinks.Count; i++)
            {
                indexByKey.TryAdd(LabelDerivation.NormalizeUrl(contentLinks[i].Url), i);
            }

            List<int> IndicesOf(LinkLabelKind kind) => currentConfig.UserLabels
                .Where(l => l.Kind == kind)
                .OrderBy(l => l.Rank ?? int.MaxValue)
                .Select(l => indexByKey.TryGetValue(LabelDerivation.NormalizeUrl(l.Url), out var idx) ? idx : -1)
                .Where(idx => idx >= 0)
                .ToList();

            sb.AppendLine();
            sb.AppendLine("USER-LABELED GROUND TRUTH — NEVER violate these regardless of the change below:");
            sb.AppendLine($"  articles, in required order: [{string.Join(", ", IndicesOf(LinkLabelKind.Article))}]");
            sb.AppendLine($"  ads/hidden — keep excluded: [{string.Join(", ", IndicesOf(LinkLabelKind.Ad).Concat(IndicesOf(LinkLabelKind.Ignore)))}]");
            sb.AppendLine($"  menu links — keep out of sections AND out of exclude_indices: [{string.Join(", ", IndicesOf(LinkLabelKind.Menu))}]");
        }

        if (currentConfig.UserInstructions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("EARLIER USER INSTRUCTIONS (already applied — still in force):");
            foreach (var earlier in currentConfig.UserInstructions)
            {
                sb.AppendLine($"  • {earlier}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("THE ONE CHANGE THE USER TYPED (apply only this, keep the rest identical):");
        sb.AppendLine($"  • {instruction.Trim()}");
        sb.AppendLine();
        sb.Append("Return the full edited layout.");
        return sb.ToString();
    }

    /// <summary>workspace-t1ok.6: system prompt for the label-generalization fallback.</summary>
    private static string BuildLabelsSystemPrompt(bool hasScreenshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are learning a homepage layout from links the user HAND-LABELED. The labels are");
        sb.AppendLine("GROUND TRUTH — never override one, no matter what the page looks like.");
        sb.AppendLine("Work in link INDEX NUMBERS only — never CSS selectors or URLs; the app derives those itself.");
        sb.AppendLine(VisionGuidance(hasScreenshot));
        sb.AppendLine();
        sb.AppendLine("Hard requirements:");
        sb.AppendLine("- Every ARTICLE index must appear in a section, and section order must present the");
        sb.AppendLine("  labeled articles in the given order (the first-labeled article leads the page).");
        sb.AppendLine("- Every AD and HIDDEN index goes in exclude_indices.");
        sb.AppendLine("- MENU indices are routed by the app: put them in NO section and NOT in exclude_indices.");
        sb.AppendLine("- GENERALIZE: a section should capture the OTHER links shaped like its labeled");
        sb.AppendLine("  articles (same repeating block/cluster), so the layout survives when today's");
        sb.AppendLine("  links rotate out tomorrow. Do the same for ads: exclude the whole ad slot's");
        sb.AppendLine("  links, not just the one labeled example.");
        sb.AppendLine("- Keep parts of the CURRENT layout that don't conflict with a label.");
        sb.AppendLine();
        sb.AppendLine("Return the FULL layout as indices: every section's name + story_indices +");
        sb.AppendLine("start_collapsed, and exclude_indices. Set `confidence` and leave `confirm_question`");
        sb.Append("null unless something is genuinely ambiguous (then ONE short question with durable options).");
        return sb.ToString();
    }

    /// <summary>workspace-t1ok.6: user prompt — numbered links + current layout + the labels as indices.</summary>
    private static string BuildLabelsUserPrompt(
        List<LinkInfo> contentLinks,
        string pageUrl,
        SiteHierarchyConfig currentConfig,
        IReadOnlyList<UserLinkLabel> labels)
    {
        var sb = new StringBuilder();
        sb.Append(BuildCuratedUserPrompt(contentLinks, pageUrl));
        sb.AppendLine();
        sb.AppendLine("CURRENT LAYOUT (keep what doesn't conflict with the labels):");
        if (currentConfig.Sections.Count == 0)
        {
            sb.AppendLine("  (no sections yet)");
        }

        List<int> MembersOf(HierarchySection sec) => Enumerable.Range(0, contentLinks.Count)
            .Where(idx => NavigationTreeBuilder.MatchesSection(contentLinks[idx], sec))
            .ToList();

        for (int i = 0; i < currentConfig.Sections.Count; i++)
        {
            var s = currentConfig.Sections[i];
            var collapsed = s.StartCollapsed ? " (collapsed)" : string.Empty;
            sb.AppendLine($"  section {i + 1}: \"{s.Name}\"{collapsed} — links [{string.Join(", ", MembersOf(s))}]");
        }

        var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < contentLinks.Count; i++)
        {
            indexByKey.TryAdd(LabelDerivation.NormalizeUrl(contentLinks[i].Url), i);
        }

        List<int> IndicesOf(LinkLabelKind kind) => labels
            .Where(l => l.Kind == kind)
            .OrderBy(l => l.Rank ?? int.MaxValue)
            .Select(l => indexByKey.TryGetValue(LabelDerivation.NormalizeUrl(l.Url), out var idx) ? idx : -1)
            .Where(idx => idx >= 0)
            .ToList();

        sb.AppendLine();
        sb.AppendLine("THE USER'S HAND LABELS (ground truth — never violate these):");
        sb.AppendLine($"  ARTICLES in required order: [{string.Join(", ", IndicesOf(LinkLabelKind.Article))}]");
        sb.AppendLine($"  ADS — must be in exclude_indices: [{string.Join(", ", IndicesOf(LinkLabelKind.Ad))}]");
        sb.AppendLine($"  HIDDEN — must be in exclude_indices: [{string.Join(", ", IndicesOf(LinkLabelKind.Ignore))}]");
        sb.AppendLine($"  MENU links — the app routes these; put them in NO section and do NOT exclude them: [{string.Join(", ", IndicesOf(LinkLabelKind.Menu))}]");
        sb.AppendLine();
        sb.Append("Return the full layout as indices, generalized to survive link churn.");
        return sb.ToString();
    }

    private static string DescribeOption(SetupOption option)
    {
        var idParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(option.ParentSelector))
        {
            idParts.Add($"selector={option.ParentSelector}");
        }

        if (!string.IsNullOrWhiteSpace(option.UrlPattern))
        {
            idParts.Add($"url={option.UrlPattern}");
        }

        var idText = idParts.Count > 0 ? $" [{string.Join(", ", idParts)}]" : string.Empty;
        var indices = option.ExampleLinkIndices.Count > 0
            ? $" (links {string.Join(",", option.ExampleLinkIndices)})"
            : string.Empty;
        return $"{option.Label}{idText}{indices}";
    }

    private static List<ChatMessage> BuildMessages(string systemPrompt, string userPrompt, byte[]? screenshot)
    {
        // workspace-80vp3: the last gate before a prompt leaves this computer.
        PrivateDocuments.GuardText(userPrompt);

        var userParts = new List<ChatMessageContentPart>();
        if (screenshot is { Length: > 0 })
        {
            userParts.Add(ChatMessageContentPart.CreateImagePart(
                BinaryData.FromBytes(screenshot),
                "image/png"));
        }

        userParts.Add(ChatMessageContentPart.CreateTextPart(userPrompt));

        return new List<ChatMessage>
        {
            new SystemChatMessage(systemPrompt),
            new UserChatMessage(userParts),
        };
    }

    private ChatCompletionOptions BuildOptions(
        string schemaName,
        BinaryData schema,
        string schemaDescription,
        string? reasoningEffortOverride = null,
        int? maxOutputTokensOverride = null)
    {
        var options = new ChatCompletionOptions
        {
            ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat(
                jsonSchemaFormatName: schemaName,
                jsonSchema: schema,
                jsonSchemaFormatDescription: schemaDescription,
                jsonSchemaIsStrict: true),
            MaxOutputTokenCount = maxOutputTokensOverride is > 0
                ? Math.Max(_config.MaxTokens, maxOutputTokensOverride.Value)
                : _config.MaxTokens,
        };

        // ReasoningEffortLevel is gpt-5 / o-series only; the SDK's "Minimal"
        // member is marked experimental but is exactly the right knob for
        // classification work. Anything else falls back to no override.
        // workspace-5oe9.4: a per-call override lets the one-time AI setup
        // request a higher effort (e.g. "low") for genuine reordering while the
        // config default stays "minimal" for cheap revisits.
        // workspace-r8on: reasoning_effort is an OpenAI-only request field — a
        // local OpenAI-compatible endpoint (Ollama) rejects it with HTTP 400. When
        // the layout judge is routed to a local endpoint, omit it entirely.
        var effort = string.IsNullOrWhiteSpace(reasoningEffortOverride)
            ? _config.ReasoningEffort
            : reasoningEffortOverride;
#pragma warning disable OPENAI001 // Experimental API
        if (LayoutEndpoint() is null && TryMapReasoningEffort(effort, out var level))
        {
            options.ReasoningEffortLevel = level;
        }
#pragma warning restore OPENAI001

        return options;
    }

#pragma warning disable OPENAI001 // Experimental API surface for reasoning levels
#pragma warning disable SA1204 // grouped with the instance method that calls it
    private static bool TryMapReasoningEffort(string? value, out ChatReasoningEffortLevel level)
    {
        level = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "minimal":
                level = ChatReasoningEffortLevel.Minimal;
                return true;
            case "low":
                level = ChatReasoningEffortLevel.Low;
                return true;
            case "medium":
                level = ChatReasoningEffortLevel.Medium;
                return true;
            case "high":
                level = ChatReasoningEffortLevel.High;
                return true;
            default:
                return false;
        }
    }
#pragma warning restore SA1204
#pragma warning restore OPENAI001

    private static async Task<string> DefaultChatCompleterAsync(
        string apiKey,
        string model,
        IEnumerable<ChatMessage> messages,
        ChatCompletionOptions options,
        CancellationToken cancellationToken,
        string? baseUrl = null)
    {
        // workspace-r8on: an OpenAI-compatible base URL (e.g. a local Ollama) routes
        // the call off the OpenAI API — same SDK, no new dependency.
        var client = string.IsNullOrWhiteSpace(baseUrl)
            ? new ChatClient(model, new ApiKeyCredential(apiKey))
            : new ChatClient(model, new ApiKeyCredential(apiKey), new OpenAIClientOptions { Endpoint = new Uri(baseUrl) });
        var result = await client.CompleteChatAsync(messages, options, cancellationToken).ConfigureAwait(false);
        var completion = result.Value;

        if (!string.IsNullOrEmpty(completion.Refusal))
        {
            throw new InvalidOperationException(
                $"OpenAI refused the request: {completion.Refusal}");
        }

        var sb = new StringBuilder();
        foreach (var part in completion.Content)
        {
            if (part.Kind == ChatMessageContentPartKind.Text)
            {
                sb.Append(part.Text);
            }
        }

        // workspace-i1lv: on a reasoning model, hitting max_completion_tokens
        // (finish_reason=length) — or otherwise returning no text — means the
        // reasoning burned the budget before any JSON was emitted. Surface it as
        // a typed truncation so the caller retries with a LARGER cap instead of
        // failing on a bare JsonException the wizard blames on the network.
        if (completion.FinishReason == ChatFinishReason.Length || sb.Length == 0)
        {
            throw new LayoutTruncationException(
                options.MaxOutputTokenCount,
                completion.Usage?.OutputTokenDetails?.ReasoningTokenCount);
        }

        return sb.ToString();
    }

    // ---- workspace-r8on: per-role model + endpoint resolution (settings store
    // first, then config) so the Setup switch takes effect without a restart. ----
    private string? Setting(string key)
    {
        var value = _settingsStore.Get(key);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private string JudgeModel() => Setting("LayoutModel") ?? _config.JudgeModel;

    private string VerifyModel() => Setting("VerifyModel") ?? _config.VerifyModel;

    private string? LayoutEndpoint() =>
        Setting("LayoutEndpoint") ?? (string.IsNullOrWhiteSpace(_config.LayoutEndpoint) ? null : _config.LayoutEndpoint);

    private string? LayoutApiKey() =>
        Setting("LayoutApiKey") ?? (string.IsNullOrWhiteSpace(_config.LayoutApiKey) ? null : _config.LayoutApiKey);

    /// <summary>
    /// The credential for a chat call: when a local <see cref="LayoutEndpoint"/> is
    /// configured, an OpenAI key is NOT required — use the (dummy) layout key. Else
    /// the shared OpenAI key.
    /// </summary>
    private string? ResolveChatApiKey() =>
        LayoutEndpoint() is not null ? (LayoutApiKey() ?? "ollama") : GetApiKey();

    private string? GetApiKey()
    {
        var storedKey = _settingsStore.Get("OpenAiApiKey");
        if (!string.IsNullOrWhiteSpace(storedKey))
        {
            return storedKey;
        }

        if (!string.IsNullOrWhiteSpace(_ttsConfig.ApiKey))
        {
            return _ttsConfig.ApiKey;
        }

        var envKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        return string.IsNullOrWhiteSpace(envKey) ? null : envKey;
    }

#pragma warning disable SA1202 // internal test seam grouped with the production code that produces it
    /// <summary>
    /// Parses the strict-schema hierarchy response into the domain
    /// <see cref="SiteHierarchyConfig"/>. Exposed internally so unit tests
    /// can drive the parser without round-tripping through OpenAI.
    /// </summary>
    internal static SiteHierarchyConfig ParseHierarchyResponse(
        string responseText, string domain, string pageUrl, string modelVersion)
    {
        var jsonText = StripOptionalFences(responseText);

        // Two shapes are tolerated: the strict-schema {"sections":[...]}
        // wrapper, and the legacy bare array form (kept so the retry path
        // still parses if the model decides to drop the wrapper).
        List<AiSectionResponse>? sections = null;
        var trimmed = jsonText.TrimStart();
        if (trimmed.StartsWith('{'))
        {
            var wrapper = JsonSerializer.Deserialize<AiHierarchyEnvelope>(jsonText, ParseOptions);
            sections = wrapper?.Sections;
        }
        else if (trimmed.StartsWith('['))
        {
            sections = JsonSerializer.Deserialize<List<AiSectionResponse>>(jsonText, ParseOptions);
        }

        if (sections is null)
        {
            throw new JsonException("Failed to deserialize AI hierarchy response");
        }

        var hierarchySections = sections
            .Select((s, i) => new HierarchySection
            {
                Name = HumanizeSectionName(s.Name, i),
                SortOrder = i,
                ParentSelectors = s.ParentSelectors ?? new List<string>(),
                UrlPatterns = s.UrlPatterns ?? new List<string>(),
                StartCollapsed = s.StartCollapsed,
            })
            .ToList();

        var urlPattern = ScrapingStrategies.DocumentOrderStrategy.BuildUrlPattern(pageUrl);

        return new SiteHierarchyConfig
        {
            Domain = domain,
            UrlPattern = urlPattern,
            Sections = hierarchySections,
            CreatedAt = DateTime.UtcNow,
            ModelVersion = modelVersion,
        };
    }

    /// <summary>
    /// Parses the strict-schema curated response into an
    /// <see cref="AiCuratedResult"/>. Exposed internally for unit tests.
    /// </summary>
    internal static AiCuratedResult ParseCuratedResponse(
        string responseText, List<LinkInfo> contentLinks)
    {
        var jsonText = StripOptionalFences(responseText);

        var parsed = JsonSerializer.Deserialize<AiCuratedResponse>(jsonText, ParseOptions)
            ?? throw new JsonException("Failed to deserialize AI curated response");

        string KeyAt(int idx) =>
            idx >= 0 && idx < contentLinks.Count
                ? AiCuratedResult.KeyFor(contentLinks[idx].Url)
                : string.Empty;

        var excludedKeys = (parsed.Excluded ?? new List<int>())
            .Select(KeyAt)
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var storyKeys = (parsed.Stories ?? new List<int>())
            .Select(KeyAt)
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var sectionsOut = new List<AiCuratedSection>();
        if (parsed.Sections != null)
        {
            foreach (var s in parsed.Sections)
            {
                var sectionKeys = (s.StoryIndices ?? new List<int>())
                    .Select(KeyAt)
                    .Where(k => k.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (sectionKeys.Count == 0)
                {
                    continue;
                }

                sectionsOut.Add(new AiCuratedSection
                {
                    Name = HumanizeSectionName(s.Name, sectionsOut.Count),
                    StoryLinkKeys = sectionKeys,
                    StartCollapsed = s.StartCollapsed,
                });
            }
        }

        return new AiCuratedResult
        {
            ExcludedLinkKeys = excludedKeys,
            StoryOrderLinkKeys = storyKeys,
            Sections = sectionsOut,
            AnalyzedAt = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// workspace-5oe9.7: parses the round-1 setup response and CLAMPS it to the
    /// configured limits — at most <paramref name="maxQuestions"/> questions,
    /// at most <see cref="MaxOptionsPerQuestion"/> options each, and at most
    /// <see cref="MaxExampleIndicesPerOption"/> indices per option — so a
    /// misbehaving model can never blow past the wizard's bounds.
    /// </summary>
    internal static SiteSetupProposal ParseSetupQuestions(
        string responseText, int maxQuestions, IReadOnlyList<LinkInfo>? contentLinks = null)
    {
        var jsonText = StripOptionalFences(responseText);
        var parsed = JsonSerializer.Deserialize<SetupQuestionsResponse>(jsonText, ParseOptions)
            ?? throw new JsonException("Failed to deserialize setup-questions response");

        var pattern = parsed.ProposedPattern ?? new ProposedPatternResponse();
        var proposed = new ProposedPattern
        {
            TopStory = pattern.TopStory != null ? MapOption(pattern.TopStory, contentLinks) : null,
            Tiers = (pattern.Tiers ?? new()).Select(o => MapOption(o, contentLinks)).ToList(),
            Exclude = (pattern.Exclude ?? new()).Select(o => MapOption(o, contentLinks)).ToList(),
        };

        var questions = (parsed.Questions ?? new())
            .Take(Math.Max(0, maxQuestions))
            .Select(q => new SetupQuestion
            {
                Id = string.IsNullOrWhiteSpace(q.Id) ? Guid.NewGuid().ToString("N")[..8] : q.Id!,
                Prompt = q.Prompt ?? string.Empty,
                Kind = MapQuestionKind(q.Kind),
                DefaultAnswer = q.DefaultAnswer ?? string.Empty,
                Options = (q.Options ?? new())
                    .Take(MaxOptionsPerQuestion)
                    .Select(o => MapOption(o, contentLinks))
                    .ToList(),
            })
            .ToList();

        return new SiteSetupProposal { ProposedPattern = proposed, Questions = questions };
    }

    /// <summary>
    /// workspace-5oe9.7: parses the round-2 response into a durable
    /// <see cref="SiteHierarchyConfig"/>. workspace-45ji: the model now returns
    /// story_indices / exclude_indices ONLY, so <see cref="SelectorDerivation"/>
    /// over a section's links is the PRIMARY source of durable identifiers. The
    /// "use model-supplied selectors when present" branches are retained as a
    /// defensive net for legacy/canned responses (and unit tests) — in production
    /// they no longer fire because the schema forbids selectors. workspace-romy.8:
    /// wrapped in <see cref="InferredPattern"/> with confidence + optional confirm.
    /// </summary>
    internal static InferredPattern ParsePatternFromAnswers(
        string responseText, List<LinkInfo> contentLinks, string pageUrl, string modelVersion)
    {
        var jsonText = StripOptionalFences(responseText);
        var parsed = JsonSerializer.Deserialize<SetupPatternResponse>(jsonText, ParseOptions)
            ?? throw new JsonException("Failed to deserialize infer-pattern response");

        List<LinkInfo> LinksAt(IEnumerable<int>? indices) =>
            (indices ?? Enumerable.Empty<int>())
                .Where(i => i >= 0 && i < contentLinks.Count)
                .Select(i => contentLinks[i])
                .ToList();

        var sections = new List<HierarchySection>();
        var railExcludeSelectors = new List<string>();
        var railExcludeUrlPatterns = new List<string>();
        foreach (var s in parsed.Sections ?? new())
        {
            var members = LinksAt(s.StoryIndices);

            // workspace-romy.10: sanitize model selectors — date/item-stamped
            // id fragments (div.item#260611p108) match one link today and
            // nothing tomorrow; stripping them only broadens the match.
            var selectors = (s.ParentSelectors ?? new())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(SelectorDerivation.StripVolatileIds)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // workspace-q77e: a model that returns a section's lead-article slug
            // as a url_pattern pins the section to ONE story — durable today,
            // dead tomorrow. Strip those the same way StripVolatileIds strips
            // date-stamped ids; an emptied list then re-derives a real shared
            // segment below.
            var urlPatterns = SelectorDerivation.StripVolatileUrlPatterns(s.UrlPatterns ?? new());

            // B3 fallback only when the model omitted durable identifiers.
            if (selectors.Count == 0 && members.Count > 0)
            {
                selectors = SelectorDerivation.DeriveParentSelectors(members);
            }

            // workspace-q77e: only derive a url_pattern when the section has NO
            // durable selector to stand on. Bolting a derived path onto a
            // selector-identified section adds nothing but risk — for a
            // one-story section (e.g. the lead) DeriveUrlPatterns re-emits that
            // story's own slug, undoing the volatile-pattern strip above.
            if (urlPatterns.Count == 0 && selectors.Count == 0 && members.Count > 0)
            {
                urlPatterns = SelectorDerivation.DeriveUrlPatterns(members);
            }

            if (selectors.Count == 0 && urlPatterns.Count == 0)
            {
                continue; // no durable identifier — skip this section
            }

            // workspace-q77e/ycdc: a sponsor / podcast / promo / calendar rail is
            // NOT a section — the model keeps trying to "hide" it as a collapsed
            // low-priority section (it even names them "promos", "Featured
            // podcasts", "(keep out)"), which still renders the junk. Route its
            // durable identifiers to the exclude lists instead.
            //
            // workspace-ycdc: this demotion is now UNCONDITIONAL. The old
            // never-demote-the-first-kept-section guard leaked a rail-named LEAD
            // whenever the model's ONLY section was a rail (techmeme first-shot
            // variance: a sole "From Mediagazer / Promos" section rendered as the
            // layout, coverage 44/132). A rail-named sole section is a DEGENERATE
            // signal, not a lead — demoting it to the excludes leaves zero real
            // sections, and HierarchyRouteResolver falls to the flat document-order
            // guardrail (all stories, rails excluded) instead of a junk lead. The
            // narrow whole-word rail regex keeps false positives off real feeds.
            if (IsNonStoryRailSectionName(s.Name))
            {
                railExcludeSelectors.AddRange(selectors);
                railExcludeUrlPatterns.AddRange(urlPatterns);
                continue;
            }

            sections.Add(new HierarchySection
            {
                Name = HumanizeSectionName(s.Name, sections.Count),
                SortOrder = sections.Count,
                ParentSelectors = selectors,
                UrlPatterns = urlPatterns,
                StartCollapsed = s.StartCollapsed,
            });
        }

        var excludeSelectors = (parsed.ExcludeSelectors ?? new())
            .Concat(railExcludeSelectors)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(SelectorDerivation.StripVolatileIds)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var excludeUrlPatterns = SelectorDerivation.StripVolatileUrlPatterns(
            (parsed.ExcludeUrlPatterns ?? new())
                .Concat(railExcludeUrlPatterns)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal))
            .ToList();

        // workspace-9k27.5: excludes get the same volatility stripping as
        // section url_patterns — a single-article slug exclude matches nothing
        // on the next visit anyway, and the index-derived fallback below no
        // longer unions headline-slug segments (MeaningfulPathSegments drops
        // them), so one excluded hub link can't emit a page-wide '/news/' rule.

        // Fall back to deriving exclude identifiers from indices when the model
        // gave none.
        if (excludeSelectors.Count == 0 && excludeUrlPatterns.Count == 0)
        {
            var excludedLinks = LinksAt(parsed.ExcludeIndices);
            excludeSelectors = excludedLinks
                .SelectMany(l => SelectorDerivation.DiscriminatingTokens(l.ParentSelector))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            excludeUrlPatterns = excludedLinks
                .SelectMany(l => SelectorDerivation.MeaningfulPathSegments(l.Url))
                .Distinct(StringComparer.Ordinal)
                .Select(s => $"/{s}/")
                .ToList();
        }

        // workspace-9wm6: drop an over-broad exclude rule before it nukes real
        // stories. The model occasionally excludes a whole story CONTAINER (e.g.
        // 'div.itc1 > div.ifsp' on techmeme), collapsing coverage to a fraction
        // of the page. A rule that would hide a large share of the page's
        // HIGH-importance links (genuine stories) is wrong by construction; keep
        // only the surgical ones that target chrome/sponsors.
        // workspace-9k27.2: sponsored links are excluded from the guard's
        // numerator AND denominator (a legitimately large sponsor section can be
        // excluded in full); the guard also caps the UNION of all rules, not
        // just each rule individually; dropped rules are counted so the preview
        // card can tell the user their steering didn't take (instead of the
        // guard silently vetoing an explicit instruction).
        var droppedExcludeRules = 0;
        var highScore = contentLinks
            .Where(l => l.ImportanceScore >= SiteHierarchyConfig.HighImportanceScoreThreshold
                && !l.IsGroupHeader
                && !l.IsSponsored)
            .ToList();
        if (highScore.Count > 0)
        {
            // Floor of 2 — see NavigationTreeBuilder.GuardExcludeRules (small
            // pages would otherwise veto surgical single-link excludes).
            var maxHidden = Math.Max(2.0, highScore.Count * SiteHierarchyConfig.MaxExcludeHighImportanceFraction);
            var beforeGuard = excludeSelectors.Count + excludeUrlPatterns.Count;
            excludeSelectors = excludeSelectors
                .Where(sel => highScore.Count(l =>
                    !string.IsNullOrEmpty(l.ParentSelector)
                    && l.ParentSelector.Contains(sel, StringComparison.OrdinalIgnoreCase)) <= maxHidden)
                .ToList();
            excludeUrlPatterns = excludeUrlPatterns
                .Where(pat => highScore.Count(l =>
                    l.Url.Contains(pat, StringComparison.OrdinalIgnoreCase)) <= maxHidden)
                .ToList();

            // Union guard: individually-surgical rules can collectively hide most
            // of the page. Greedily drop the widest rules until the combined
            // effect is back under the cap.
            bool HiddenByAny(LinkInfo l) =>
                excludeSelectors.Any(sel => !string.IsNullOrEmpty(l.ParentSelector)
                    && l.ParentSelector.Contains(sel, StringComparison.OrdinalIgnoreCase))
                || excludeUrlPatterns.Any(pat => l.Url.Contains(pat, StringComparison.OrdinalIgnoreCase));
            while (highScore.Count(HiddenByAny) > maxHidden
                && excludeSelectors.Count + excludeUrlPatterns.Count > 0)
            {
                var widestSelector = excludeSelectors
                    .OrderByDescending(sel => highScore.Count(l => !string.IsNullOrEmpty(l.ParentSelector)
                        && l.ParentSelector.Contains(sel, StringComparison.OrdinalIgnoreCase)))
                    .FirstOrDefault();
                var widestPattern = excludeUrlPatterns
                    .OrderByDescending(pat => highScore.Count(l => l.Url.Contains(pat, StringComparison.OrdinalIgnoreCase)))
                    .FirstOrDefault();
                var selectorHits = widestSelector is null ? 0 : highScore.Count(l => !string.IsNullOrEmpty(l.ParentSelector)
                    && l.ParentSelector.Contains(widestSelector, StringComparison.OrdinalIgnoreCase));
                var patternHits = widestPattern is null ? 0 : highScore.Count(l => l.Url.Contains(widestPattern, StringComparison.OrdinalIgnoreCase));
                if (selectorHits >= patternHits && widestSelector is not null)
                {
                    excludeSelectors.Remove(widestSelector);
                }
                else if (widestPattern is not null)
                {
                    excludeUrlPatterns.Remove(widestPattern);
                }
                else
                {
                    break;
                }
            }

            // Surfaced to the user via DroppedExcludeRuleCount on the config
            // (the wizard preview footnote) — no logger in this static parser.
            droppedExcludeRules = beforeGuard - (excludeSelectors.Count + excludeUrlPatterns.Count);
        }

        // workspace-5vqk.2: the first section is NOT forced to a single lead story.
        // The old workspace-9wm6 rule pinned the lead section to MaxLinks=1 whenever
        // its selector matched several headlines that were re-claimed downstream —
        // which collapsed a flat aggregator's co-equal top cluster to one story. A
        // pick teaches a REPEATING pattern, so the lead section keeps every sibling
        // it matches; MaxLinks stays null. (The MaxLinks cap remains available for a
        // section that explicitly needs it, but the parser no longer auto-applies it.)

        // workspace-r8on: drop a section fully SUBSUMED by an earlier one, where
        // every story it matches is already claimed first-match. The tree renders
        // such a section empty, so saving it is dead weight — the techmeme judge saw
        // the model return two near-identical selectors saved as two sections that
        // both listed the same river. A section matching nothing stays, for
        // durability; only a genuine overlap with no fresh story is removed.
        sections = DropSubsumedSections(sections, contentLinks);

        // workspace-v2m8.5: an exclude rule that hides a high-importance,
        // non-sponsored link the config's OWN sections render is
        // self-contradictory — wrong by construction. Exclude patterns match by
        // SUBSTRING over the full URL, so a model-emitted hub segment such as
        // a bare technology path silently erased cross-domain stories whose
        // article URL contains the same segment, while slipping under the
        // proportional guard's floor of 2; on the 2026-07-07 techmeme run
        // thirteen such patterns helped collapse coverage to 31 of 122.
        // User-labeled rules already get story protection in LabelDerivation's
        // DeriveExcludeFor; this is the model-rule counterpart. Rails stay
        // excludable: demoted podcast and sponsor identifiers match links that
        // no kept section claims.
        if (highScore.Count > 0 && sections.Count > 0)
        {
            var renderedStories = highScore
                .Where(l => sections.Any(sec => NavigationTreeBuilder.MatchesSection(l, sec)))
                .ToList();
            if (renderedStories.Count > 0)
            {
                var beforeContradiction = excludeSelectors.Count + excludeUrlPatterns.Count;
                excludeSelectors = excludeSelectors
                    .Where(sel => !renderedStories.Any(l => !string.IsNullOrEmpty(l.ParentSelector)
                        && l.ParentSelector.Contains(sel, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                excludeUrlPatterns = excludeUrlPatterns
                    .Where(pat => !renderedStories.Any(l => l.Url.Contains(pat, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                droppedExcludeRules += beforeContradiction - (excludeSelectors.Count + excludeUrlPatterns.Count);
            }
        }

        var domain = SafeHost(pageUrl);
        var config = new SiteHierarchyConfig
        {
            Domain = domain,
            UrlPattern = ScrapingStrategies.DocumentOrderStrategy.BuildUrlPattern(pageUrl),
            Sections = sections,
            ExcludeSelectors = excludeSelectors,
            ExcludeUrlPatterns = excludeUrlPatterns,
            CreatedAt = DateTime.UtcNow,
            ModelVersion = modelVersion,
            Kind = LayoutKind.AiCurated,
            Version = 3,
            Strategy = ScrapingStrategies.AiCuratedStrategy.StrategyId,
            DroppedExcludeRuleCount = droppedExcludeRules,
        };

        // workspace-romy.8: an optional targeted confirm question, shown as
        // ignorable rows on the preview card. Clamped like round-1 questions.
        SetupQuestion? confirmQuestion = null;
        if (parsed.ConfirmQuestion is { } cq && !string.IsNullOrWhiteSpace(cq.Prompt))
        {
            confirmQuestion = new SetupQuestion
            {
                Id = "confirm",
                Prompt = cq.Prompt!,
                Kind = SetupQuestionKind.PickMain,
                Options = (cq.Options ?? new())
                    .Take(MaxOptionsPerQuestion)
                    .Select(o => MapOption(o, contentLinks))
                    .ToList(),
            };
        }

        return new InferredPattern
        {
            Config = config,
            Confidence = Math.Clamp(parsed.Confidence ?? 1.0, 0.0, 1.0),
            ConfirmQuestion = confirmQuestion,
        };
    }

    /// <summary>
    /// workspace-r8on: removes a section whose stories are ALL already claimed by an
    /// earlier section (first-match-wins, mirroring NavigationTreeBuilder). A section
    /// that matches nothing on this page is KEPT (it may match after a revisit — the
    /// durability contract); only a genuine overlap that renders no fresh story is
    /// dropped, so the saved section count matches what the tree and preview show.
    /// </summary>
    private static List<HierarchySection> DropSubsumedSections(
        List<HierarchySection> sections, List<LinkInfo> contentLinks)
    {
        var stories = contentLinks.Where(l => !l.IsGroupHeader).ToList();
        var kept = new List<HierarchySection>();
        var claimed = new HashSet<LinkInfo>(ReferenceEqualityComparer.Instance);
        foreach (var section in sections)
        {
            var matched = stories.Where(l => NavigationTreeBuilder.MatchesSection(l, section)).ToList();
            if (matched.Count > 0 && matched.All(claimed.Contains))
            {
                continue; // fully subsumed by an earlier section
            }

            kept.Add(section);
            foreach (var l in matched)
            {
                claimed.Add(l);
            }
        }

        for (var i = 0; i < kept.Count; i++)
        {
            kept[i] = kept[i] with { SortOrder = i };
        }

        return kept;
    }

    /// <summary>
    /// workspace-r8on: turn a model's section name into a reader-facing label. A
    /// small local model (qwen2.5:3b) echoes the SCHEMA vocabulary — "top_story",
    /// "second_tier" — straight into the name, which then showed as the link-list
    /// section header. Snake_case / schema-key / empty names become a positional
    /// default ("Top stories" / "More stories"); a lone lowercase word is
    /// title-cased ("opinion" → "Opinion"); a genuine label is kept as-is.
    /// </summary>
    private static string HumanizeSectionName(string? name, int index)
    {
        var trimmed = (name ?? string.Empty).Trim();
        var schemaKeyLike = trimmed.Length == 0
            || trimmed.Contains('_', StringComparison.Ordinal)
            || trimmed.Equals("tiers", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("tier", StringComparison.OrdinalIgnoreCase);
        if (schemaKeyLike)
        {
            return index == 0 ? "Top stories" : "More stories";
        }

        if (char.IsLower(trimmed[0]) && !trimmed.Contains(' ', StringComparison.Ordinal))
        {
            return char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
        }

        return trimmed;
    }

    private static SetupOption MapOption(OptionResponse o, IReadOnlyList<LinkInfo>? contentLinks)
    {
        var parentSelector = SelectorDerivation.StripVolatileIds(o.ParentSelector ?? string.Empty);
        var urlPattern = o.UrlPattern ?? string.Empty;
        var indices = (o.ExampleLinkIndices ?? new()).Take(MaxExampleIndicesPerOption).ToList();

        // workspace-45ji: the model returns INDICES only — derive the option's
        // durable identifier from its example links in code. (A model-supplied
        // selector, if any — legacy responses / tests — is still honoured.)
        if (string.IsNullOrWhiteSpace(parentSelector) && string.IsNullOrWhiteSpace(urlPattern)
            && contentLinks is { Count: > 0 } && indices.Count > 0)
        {
            var members = indices
                .Where(i => i >= 0 && i < contentLinks.Count)
                .Select(i => contentLinks[i])
                .ToList();
            parentSelector = SelectorDerivation.DeriveParentSelectors(members).FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrEmpty(parentSelector))
            {
                urlPattern = SelectorDerivation.DeriveUrlPatterns(members).FirstOrDefault() ?? string.Empty;
            }
        }

        return new SetupOption
        {
            Label = o.Label ?? string.Empty,
            ParentSelector = parentSelector,
            UrlPattern = urlPattern,
            ExampleLinkIndices = indices,
        };
    }

    private static SetupQuestionKind MapQuestionKind(string? kind) => kind switch
    {
        "pick_main" => SetupQuestionKind.PickMain,
        "confirm_exclude" => SetupQuestionKind.ConfirmExclude,
        "confirm_order" => SetupQuestionKind.ConfirmOrder,
        "group_by" => SetupQuestionKind.GroupBy,
        _ => SetupQuestionKind.PickMain,
    };

    /// <summary>
    /// workspace-q77e: true when the model's own section NAME marks it as a
    /// non-story rail (sponsor/advert/promo/podcast/audio/calendar). The model
    /// reliably labels these rails descriptively but then keeps them as a
    /// collapsed section; this lets the parser route them to the exclude lists.
    /// </summary>
    internal static bool IsNonStoryRailSectionName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && NonStoryRailName.IsMatch(name);

    private static string SafeHost(string url) => HierarchyDomainKey.FromUrl(url);
#pragma warning restore SA1202

    /// <summary>
    /// Strict JSON-Schema responses should never include markdown fences,
    /// but the legacy retry path could produce them. Strip defensively so a
    /// single accidental fence doesn't poison the parse.
    /// </summary>
    private static string StripOptionalFences(string responseText)
    {
        var jsonText = responseText.Trim();
        if (jsonText.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = jsonText.IndexOf('\n');
            if (firstNewline >= 0)
            {
                jsonText = jsonText[(firstNewline + 1)..];
            }

            if (jsonText.EndsWith("```", StringComparison.Ordinal))
            {
                jsonText = jsonText[..^3].TrimEnd();
            }
        }

        return jsonText;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "SonarAnalyzer.CSharp",
        "S3459:Unassigned members should be removed",
        Justification = "Properties are assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "SonarAnalyzer.CSharp",
        "S1144:Unused private types or members should be removed",
        Justification = "Properties read by deserialization")]
    private sealed class AiHierarchyEnvelope
    {
        [JsonPropertyName("sections")]
        public List<AiSectionResponse>? Sections { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "SonarAnalyzer.CSharp",
        "S3459:Unassigned members should be removed",
        Justification = "Properties are assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "SonarAnalyzer.CSharp",
        "S1144:Unused private types or members should be removed",
        Justification = "Properties are assigned/read by JSON deserialization and LINQ projection")]
    private sealed class AiSectionResponse
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("linkIndices")]
        public List<int>? LinkIndices { get; set; }

        [JsonPropertyName("parentSelectors")]
        public List<string>? ParentSelectors { get; set; }

        [JsonPropertyName("urlPatterns")]
        public List<string>? UrlPatterns { get; set; }

        [JsonPropertyName("startCollapsed")]
        public bool StartCollapsed { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "SonarAnalyzer.CSharp",
        "S3459:Unassigned members should be removed",
        Justification = "Properties are assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "SonarAnalyzer.CSharp",
        "S1144:Unused private types or members should be removed",
        Justification = "Properties read by deserialization")]
    private sealed class AiCuratedResponse
    {
        [JsonPropertyName("excluded")]
        public List<int>? Excluded { get; set; }

        [JsonPropertyName("stories")]
        public List<int>? Stories { get; set; }

        [JsonPropertyName("sections")]
        public List<AiCuratedSectionResponse>? Sections { get; set; }
    }

    // workspace-frpl.10 (B9b): single-label classify response.
    private sealed class SectionClassificationResponse
    {
        [JsonPropertyName("label")]
        public string? Label { get; set; }

        [JsonPropertyName("confidence")]
        public double Confidence { get; set; }
    }

    private sealed class LeadVerifyResponse
    {
        [JsonPropertyName("lead_index")]
        public int LeadIndex { get; set; } = -1;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "SonarAnalyzer.CSharp",
        "S3459:Unassigned members should be removed",
        Justification = "Properties are assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "SonarAnalyzer.CSharp",
        "S1144:Unused private types or members should be removed",
        Justification = "Properties read by deserialization")]
    private sealed class AiCuratedSectionResponse
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("story_indices")]
        public List<int>? StoryIndices { get; set; }

        [JsonPropertyName("start_collapsed")]
        public bool StartCollapsed { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S3459:Unassigned members should be removed", Justification = "Assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S1144:Unused private types or members should be removed", Justification = "Read by deserialization")]
    private sealed class OptionResponse
    {
        [JsonPropertyName("label")]
        public string? Label { get; set; }

        [JsonPropertyName("parent_selector")]
        public string? ParentSelector { get; set; }

        [JsonPropertyName("url_pattern")]
        public string? UrlPattern { get; set; }

        [JsonPropertyName("example_link_indices")]
        public List<int>? ExampleLinkIndices { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S3459:Unassigned members should be removed", Justification = "Assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S1144:Unused private types or members should be removed", Justification = "Read by deserialization")]
    private sealed class ProposedPatternResponse
    {
        [JsonPropertyName("top_story")]
        public OptionResponse? TopStory { get; set; }

        [JsonPropertyName("tiers")]
        public List<OptionResponse>? Tiers { get; set; }

        [JsonPropertyName("exclude")]
        public List<OptionResponse>? Exclude { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S3459:Unassigned members should be removed", Justification = "Assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S1144:Unused private types or members should be removed", Justification = "Read by deserialization")]
    private sealed class SetupQuestionResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("prompt")]
        public string? Prompt { get; set; }

        [JsonPropertyName("kind")]
        public string? Kind { get; set; }

        [JsonPropertyName("default_answer")]
        public string? DefaultAnswer { get; set; }

        [JsonPropertyName("options")]
        public List<OptionResponse>? Options { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S3459:Unassigned members should be removed", Justification = "Assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S1144:Unused private types or members should be removed", Justification = "Read by deserialization")]
    private sealed class SetupQuestionsResponse
    {
        [JsonPropertyName("proposed_pattern")]
        public ProposedPatternResponse? ProposedPattern { get; set; }

        [JsonPropertyName("questions")]
        public List<SetupQuestionResponse>? Questions { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S3459:Unassigned members should be removed", Justification = "Assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S1144:Unused private types or members should be removed", Justification = "Read by deserialization")]
    private sealed class SetupSectionResponse
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("parent_selectors")]
        public List<string>? ParentSelectors { get; set; }

        [JsonPropertyName("url_patterns")]
        public List<string>? UrlPatterns { get; set; }

        [JsonPropertyName("story_indices")]
        public List<int>? StoryIndices { get; set; }

        [JsonPropertyName("start_collapsed")]
        public bool StartCollapsed { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S3459:Unassigned members should be removed", Justification = "Assigned by JSON deserialization")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S1144:Unused private types or members should be removed", Justification = "Read by deserialization")]
    private sealed class SetupPatternResponse
    {
        [JsonPropertyName("sections")]
        public List<SetupSectionResponse>? Sections { get; set; }

        [JsonPropertyName("exclude_selectors")]
        public List<string>? ExcludeSelectors { get; set; }

        [JsonPropertyName("exclude_url_patterns")]
        public List<string>? ExcludeUrlPatterns { get; set; }

        [JsonPropertyName("exclude_indices")]
        public List<int>? ExcludeIndices { get; set; }

        // workspace-romy.8: self-assessed confidence + at most one targeted
        // confirm question (both optional for older fixtures/responses).
        [JsonPropertyName("confidence")]
        public double? Confidence { get; set; }

        [JsonPropertyName("confirm_question")]
        public ConfirmQuestionResponse? ConfirmQuestion { get; set; }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "SonarAnalyzer.CSharp",
        "S3459:Unassigned members should be removed",
        Justification = "Properties are assigned by JSON deserialization")]
    private sealed class ConfirmQuestionResponse
    {
        [JsonPropertyName("prompt")]
        public string? Prompt { get; set; }

        [JsonPropertyName("options")]
        public List<OptionResponse>? Options { get; set; }
    }
}
