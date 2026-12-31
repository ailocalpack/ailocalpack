using System.Globalization;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Languages;
using AiLocalPack.Core.Packs;
using AiLocalPack.Core.Requests;
using AiLocalPack.Core.Settings;
using AiLocalPack.Desktop.Agents;
using AiLocalPack.Desktop.Dialogs;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Desktop.Install;
using AiLocalPack.Desktop.Localization;
using AiLocalPack.Desktop.Registry;
using AiLocalPack.Desktop.Requests;
using AiLocalPack.Desktop.Resources;
using AiLocalPack.Desktop.Services;
using AiLocalPack.Desktop.ViewModels.AddGame;
using AiLocalPack.Desktop.ViewModels.Settings.Agents;
using AiLocalPack.Pipeline;
using AiLocalPack.Toolkit.Engines;
using AiLocalPack.Toolkit.Generation;
using AiLocalPack.Toolkit.Recipes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace AiLocalPack.Desktop.ViewModels.GamePage;

/// <summary>One step of the five-step header: name, state and its icon.</summary>
public sealed class GenerationStepViewModel(GenerationStage stage, string name, GenerationStepState state, bool isLast) : ObservableObject
{
    public GenerationStage Stage { get; } = stage;

    public string Name { get; } = name;

    public GenerationStepState State { get; } = state;

    /// <summary>The line to the next step (none after the last); green once this step is done.</summary>
    public bool HasLine { get; } = !isLast;

    public bool IsDone => State == GenerationStepState.Done;

    public bool IsRunning => State == GenerationStepState.Running;

    public bool IsCurrent => State is GenerationStepState.Current or GenerationStepState.Waiting;

    public bool IsPaused => State == GenerationStepState.Paused;

    public bool IsFailed => State == GenerationStepState.Failed;

    /// <summary>The name is in the text colour once the step is reached.</summary>
    public bool IsReached => State != GenerationStepState.Upcoming;

    /// <summary>Resource key of the icon: the stage's own while upcoming (and on the form), else the state's.</summary>
    public string Icon => State switch
    {
        GenerationStepState.Running => "IconLoader",
        GenerationStepState.Done => "IconCheck",
        GenerationStepState.Waiting => "IconPencil",
        GenerationStepState.Paused => "IconPause",
        GenerationStepState.Failed => "IconX",
        _ => Stage switch
        {
            GenerationStage.Setup => "IconBot",
            GenerationStage.Extract => "IconFile",
            GenerationStage.Study => "IconBrain",
            GenerationStage.Glossary => "IconTag",
            GenerationStage.Translate => "IconGlobe",
            _ => "IconPlay",
        },
    };
}

/// <summary>A line of the form's checks: ✓ / ✗ / ⟳ and its text.</summary>
public sealed class GenerationCheckViewModel(GenerationCheckState state, string text) : ObservableObject
{
    public GenerationCheckState State { get; } = state;

    public string Text { get; } = text;

    public bool IsOk => State == GenerationCheckState.Ok;

    public bool IsBad => State == GenerationCheckState.Bad;

    public bool IsPending => State == GenerationCheckState.Pending;

    /// <summary>Not a blocker, but the player should know (task 57: the agent writes its own reader).</summary>
    public bool IsWarning => State == GenerationCheckState.Warning;
}

public enum GenerationCheckState
{
    Pending,
    Ok,
    Bad,
    Warning,
}

/// <summary>A line of "Just translated": key · original (from the player's copy) · translation, ⚠ with the warning's rule.</summary>
public sealed record GenerationRecentRow(string Key, string Original, string Translation, string? Warning)
{
    public bool HasWarning => Warning is not null;
}

/// <summary>A line of the validator's list: key, rule, original → translation.</summary>
public sealed record GenerationWarningRow(string Key, string Rule, string Original, string Translation);

/// <summary>The installed pack a game update made incompatible: the start form translates only the new and changed strings on top of it (task 56).</summary>
public sealed record UpdateCandidate(string PackId, int Revision, string Title);

/// <summary>The banner above the progress card (design §6b states).</summary>
public enum GenerationBanner
{
    None,

    /// <summary>Paused by the agent's limit (teal): resumes by itself, <c>Resume now</c>.</summary>
    Limit,

    /// <summary>Paused by the player (teal): <c>Resume</c>.</summary>
    Paused,

    /// <summary>The app closed during the job (amber): <c>Resume</c> from the stage and chunk.</summary>
    Interrupted,

    /// <summary>A stage failed (red): the reason, <c>Details</c>, <c>Retry stage</c>.</summary>
    Failed,

    /// <summary>The glossary waits for the player (amber); the review card below it (task 54).</summary>
    Review,
}

/// <summary>
/// The game page's Generation tab (design §6; task 52: the start form; task 53: the progress card). The same frame for
/// every state: the five-step header and one centred card. With no open job the card is the start form:
/// the title with the language popover; the estimate tiles (strings and words, agent time, subscription days) with
/// skeletons until the size is known; the agent cards (the same rows as Settings → AI agents, with their inline
/// Install / Sign in); the checks (toolkit support, disk, agent ready, no anti-cheat); the glossary review checkbox; and
/// <c>Start generation</c>, on only by <see cref="GenerationStartRules"/> with the reason under it otherwise. Starting
/// creates the job (<see cref="GenerationService"/>), and the tab follows it from then on: the progress card (big %, the
/// stage with its counter and ETA, Pause / Resume / Retry / Cancel, a thick bar; the strings just translated; the Build
/// step with the font swap; the validator box with its list; the agent's limit; the agent activity log) under the state's
/// banner (paused by the limit or the player, interrupted, failed, waiting for review). <c>progress.json</c> and the log are
/// read again after every change and every <see cref="DetailsInterval"/> while the job runs. Once the job completed, its
/// local pack is the result card (task 55, <see cref="GenerationResultViewModel"/>) until the player discards it or starts
/// a new translation. When a game update made the installed pack incompatible or left it partly untranslated (made for
/// another version), the form is in update mode (task 56):
/// the base pack is read (<see cref="IUpdateBases"/>), the tiles count only the new and changed strings, the language is
/// the pack's, and <c>Translate new strings</c> starts a job that makes the pack's next revision.
/// </summary>
public sealed partial class GenerationTabViewModel : ObservableObject
{
    private readonly GenerationService _jobs;
    private readonly IGenerationEstimates _estimates;
    private readonly AgentsSettingsSection _agents;
    private readonly SettingsStore _settings;
    private readonly PackIndex _packIndex;
    private readonly Localizer _localizer;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly ToastService _toasts;
    private readonly InstallFlow _install;
    private readonly LocalPacks _localPacks;
    private readonly Action<LocalPack> _showInPacks;
    private readonly Func<LocalPack, PackPublishViewModel> _publish;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly IUpdateBases? _updateBases;
    private readonly CancellationTokenSource _closed = new();
    private UpdateCandidate? _update;
    private UpdateBaseLoad? _base;
    private bool _baseUnusable;
    private string? _baseError;
    private GenerationJobDetails _details = GenerationJobDetails.Empty;
    private int _detailsLoop;
    private bool _acting;
    private List<PackLanguageOption> _languages = [];
    private Game _game;
    private string _target;
    private bool _activated;
    private bool _agentPicked;
    private int _estimateRun;
    private GenerationSizeEstimate? _estimate;
    private string? _estimateError;

    [ObservableProperty]
    private string _languageQuery = string.Empty;

    [ObservableProperty]
    private bool _reviewGlossary;

    [ObservableProperty]
    private GenerationQuality _quality = GenerationQuality.Balanced;

    [ObservableProperty]
    private bool _webLookup = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStartError))]
    private string _startError = string.Empty;

    [ObservableProperty]
    private EstimateState _estimateState = EstimateState.Estimating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionError))]
    private string _actionError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WarningsToggleText))]
    private bool _isWarningsOpen;

    [ObservableProperty]
    private bool _isLogOpen;

    private bool _starting;
    private readonly TranslationRequests? _requests;
    private readonly FixService? _fixes;
    private readonly IFilePicker? _picker;
    private readonly RecipeTools _tools;
    private RequestKey? _takeKey;

    /// <summary>The engine the catalog or the last automatic estimate found; <c>null</c> until known.</summary>
    private EngineKind? _detected;

    /// <summary>The reader the player picked (<see cref="GenerationOptions.Reader"/>); <c>null</c> = the detected engine's.</summary>
    private string? _reader;

    /// <summary>"Tell the 13 players who asked that I'm translating" (task 74), on by default unless someone else is on it.</summary>
    [ObservableProperty]
    private bool _takeRequest;

    public GenerationTabViewModel(
        Game game,
        string language,
        GenerationService jobs,
        IGenerationEstimates estimates,
        AgentsSettingsSection agents,
        SettingsStore settings,
        PackIndex packIndex,
        Localizer localizer,
        IUiDispatcher ui,
        IDialogService dialogs,
        ToastService toasts,
        InstallFlow install,
        LocalPacks localPacks,
        Action<LocalPack> showInPacks,
        Func<LocalPack, PackPublishViewModel> publish,
        TimeProvider time,
        ILogger logger,
        IUpdateBases? updateBases = null,
        UpdateCandidate? update = null,
        TranslationRequests? requests = null,
        FixService? fixes = null,
        IFilePicker? picker = null,
        RecipeTools? tools = null)
    {
        _tools = tools ?? RecipeTools.Builtin;
        _detected = EngineKind.TryParse(game.Engine, out var engine) && engine.Engine != GameEngine.Unknown ? engine : null;
        _requests = requests;
        _fixes = fixes;
        _picker = picker;
        _publish = publish;
        _game = game;
        _updateBases = updateBases;
        _update = updateBases is null ? null : update;
        _target = language;
        Language = language;
        _jobs = jobs;
        _estimates = estimates;
        _agents = agents;
        _settings = settings;
        _packIndex = packIndex;
        _localizer = localizer;
        _ui = ui;
        _dialogs = dialogs;
        _toasts = toasts;
        _install = install;
        _localPacks = localPacks;
        _showInPacks = showInPacks;
        _time = time;
        _logger = logger;
        foreach (var card in agents.Agents.Select(row => new GenerationAgentCard(row, localizer, Pick)))
        {
            card.StateChanged += OnAgentStateChanged;
            Agents.Add(card);
        }

        _addModelTile = new GenerationAddModelTile(new RelayCommand(AddModel));
        SyncModelCards();
        agents.ModelsChanged += OnModelsChanged;

        StartCommand = new AsyncRelayCommand(StartAsync, () => CanStart);
        RetryEstimateCommand = new RelayCommand(Estimate, () => EstimateState == EstimateState.Failed);
        PauseCommand = new RelayCommand(Pause, () => IsRunning && !_acting);
        ResumeCommand = new AsyncRelayCommand(ResumeAsync, () => CanResume);
        CancelCommand = new RelayCommand(AskCancel, () => Job is not null && !_acting);
        DetailsCommand = new RelayCommand(ShowDetails, () => Job is not null);
        ContinueCommand = new AsyncRelayCommand(ContinueAsync, () => CanResume && Review?.CanContinue == true);
        RegenerateCommand = new RelayCommand(AskRegenerate, () => CanResume && Review?.IsLoaded == true);
        ToggleWarningsCommand = new RelayCommand(() => IsWarningsOpen = !IsWarningsOpen);
        ToggleLogCommand = new RelayCommand(() => IsLogOpen = !IsLogOpen);
        CompareQualitiesCommand = new RelayCommand(CompareQualities);
        QualityOptions = [.. GenerationQualityTexts.All.Select(q => new GenerationQualityOption(q, PickQuality))];
        ReaderOptions = GenerationReaderTexts.Options(_tools, PickReader);
        SyncReaderOptions();
        SyncConversation();
        SelectDefaultAgent();
        BuildLanguages();
        Steps = BuildSteps();
        SyncReview();
        _installBusy = _install.IsBusy;
        _install.Changed += OnInstallChanged;
        if (_fixes is not null)
        {
            _fixes.Changed += OnFixChanged;
            _fixes.Progressed += OnFixProgressed;
            _fixes.LimitsChanged += OnLimitsChanged;
        }

        RefreshRequest();
    }

    // ---------- Fix with AI (task 75, design §6e) ----------

    /// <summary>The conversation with the agent under the result, or <c>null</c> without a result (or without the fix service).</summary>
    public FixViewModel? Fix { get; private set; }

    public bool ShowFix => Fix is { } fix && (ShowResult || IsArchived && fix.HasItems);

    /// <summary>
    /// The result card folds (no tiles, warnings or footer) once the player played the translation or asked for a fix:
    /// the conversation is what matters then.
    /// </summary>
    public bool IsResultFolded => Result is { } r && Fix is { } f && (r.IsTried || f.HasItems && f.Items.Any(i => i is FixPlayerItem));

    public bool ShowResultDetails => ShowResult && !IsResultFolded;

    // ---------- One conversation (decided 2026-11-14, design §6) ----------

    /// <summary>
    /// The job's story at the top of the conversation: the start request as the player's message, a line per finished
    /// stage; the running stage's card (progress, glossary review, banner), the result and the fixes follow it.
    /// </summary>
    public IReadOnlyList<GenerationStoryItem> Story => GenerationStory.Of(_current?.Job, Job is null ? Result?.Pack : null, _localizer);

    /// <summary>Everything after the start form is one thread.</summary>
    public bool ShowThread => !ShowForm;

    /// <summary>The slim bar: none over a conversation that can only be read.</summary>
    public bool ShowBar => ShowRunBar || ShowResultBar;

    /// <summary>The slim bar over the thread while the job runs: the steps in small and the overall %.</summary>
    public bool ShowRunBar => Job is not null;

    /// <summary>The slim bar once there is a result: the translation, Publish, Drafts.</summary>
    public bool ShowResultBar => Job is null && Result is not null;

    /// <summary>"Your translation into Русский".</summary>
    public string ResultBarTitle => Result is { } r ? _localizer.Format(nameof(Strings.Gen_Bar_Title), LanguageNames.Native(r.Pack.Manifest.Language)) : string.Empty;

    /// <summary>The composer docked at the bottom of the page: the fix composer once a result exists, a disabled one before.</summary>
    public bool ShowComposer => !ShowForm && !IsArchived;

    /// <summary>Before the result (or without fixes) the docked composer is a disabled box saying when it opens.</summary>
    public bool ShowComposerStub => ShowComposer && !ShowFix;

    /// <summary>"Once the translation is built, tell Claude Code here what to change."</summary>
    public string ComposerStubText => (Job ?? Result?.Result.Job) is { } job
        ? _localizer.Format(nameof(Strings.Gen_Composer_Later), AgentInfo.Of(job.Agent).Name)
        : string.Empty;

    private void SyncFix()
    {
        if (_fixes is null || _current is not { Job.IsOpen: false } conversation)
        {
            Fix = null;
            return;
        }

        if (_fixByJob.TryGetValue(conversation.Id, out var fix))
        {
            fix.Refresh();
        }
        else
        {
            fix = new FixViewModel(_game, _fixes, _install, _localPacks, _localizer, _picker, _dialogs, PublishPack, AgentInfo.Of(conversation.Job.Agent).Name, conversation.Id, conversation.Job.Agent, _time);
            _fixByJob[conversation.Id] = fix;
        }

        Fix = fix;
        Result?.Fold(IsResultFolded);
    }

    /// <summary>"Publish this one" in the Drafts menu: the result's own publish (task 61).</summary>
    private void PublishPack(LocalPack pack)
    {
        if (Result?.Publish.PublishCommand is { } publish && publish.CanExecute(null))
        {
            publish.Execute(null);
        }
    }

    private int _progressPosted;

    /// <summary>The agent did one more thing: only the running turn's feed follows, many reports in one go.</summary>
    private void OnLimitsChanged(object? sender, EventArgs e) => _ui.Post(() => Fix?.RefreshLimits());

    private void OnFixProgressed(object? sender, GameId game)
    {
        if (game != _game.Id || Interlocked.Exchange(ref _progressPosted, 1) == 1)
        {
            return;
        }

        _ui.Post(() =>
        {
            Interlocked.Exchange(ref _progressPosted, 0);
            Fix?.RefreshLive();
        });
    }

    private void OnFixChanged(object? sender, GameId game)
    {
        if (game != _game.Id)
        {
            return;
        }

        _ui.Post(() =>
        {
            Fix?.Refresh();
            Result?.Fold(IsResultFolded);
            SyncRows(_jobs.Conversations(_game.Id));
            OnPropertyChanged(nameof(ShowConversations));
            OnPropertyChanged(nameof(Fix));
            OnPropertyChanged(nameof(ShowFix));
            OnPropertyChanged(nameof(IsResultFolded));
            OnPropertyChanged(nameof(ShowResultDetails));
            OnPropertyChanged(nameof(ShowComposerStub));
        });
    }

    // ---------- Frame ----------

    /// <summary>The shown conversation's job while it is open (the progress card), else <c>null</c>.</summary>
    public GenerationJob? Job { get; private set; }

    public bool ShowForm => _current is null;

    /// <summary>The shown conversation's local pack (task 55, design §6d), else <c>null</c>.</summary>
    public GenerationResultViewModel? Result { get; private set; }

    public bool ShowResult => Result is not null;

    /// <summary>Why Discard or New translation didn't happen, under the result card.</summary>
    public bool ShowResultError => ShowResult && HasActionError;

    /// <summary>The progress card: a job that doesn't wait for the glossary review.</summary>
    public bool ShowProgress => Job is not null && Review is null;

    /// <summary>The glossary review (task 54, design §6c) while the job waits for it, else <c>null</c>.</summary>
    public GlossaryReviewViewModel? Review { get; private set; }

    public bool ShowReview => Review is not null;

    /// <summary><c>Continue to translation</c>: the edits saved, the translation starts.</summary>
    public IAsyncRelayCommand ContinueCommand { get; }

    /// <summary><c>Regenerate</c>: asks, then the agent drafts the glossary again, keeping the player's edits.</summary>
    public IRelayCommand RegenerateCommand { get; }

    /// <summary>Setup + the four pipeline stages (five with Study for a Thorough job).</summary>
    public IReadOnlyList<GenerationStepViewModel> Steps { get; private set; }

    // ---------- Translation request (task 74) ----------

    /// <summary>The request for the game into the form's language, or <c>null</c> without the requests service.</summary>
    public RequestView? Request => _requests?.ViewOf(_game.Id, Language);

    /// <summary>The form's strip and checkbox: players asked for this translation (not in update mode).</summary>
    public bool ShowRequest => ShowForm && !IsUpdateMode && Request is { Exists: true, Discussion: not null };

    /// <summary>"13 players asked for a translation into Русский. Publishing yours closes their request and tells all of them."</summary>
    public string RequestStripText => Request is { } r ? _localizer.Plural(nameof(Strings.Gen_Request_Strip_One), r.Votes, LanguageName) : string.Empty;

    /// <summary>"Tell the 13 players who asked that I'm translating (posted on GitHub under my name)".</summary>
    public string TakeRequestText => Request is { } r ? _localizer.Plural(nameof(Strings.Gen_Request_Take_One), r.Votes) : string.Empty;

    /// <summary>"alice is already translating it (45 %); you can still make your own." while someone else's claim is live.</summary>
    public string RequestOtherClaimText => Request?.Claim is { ByMe: false } c
        ? _localizer.Format(nameof(Strings.Gen_Request_OtherClaim), c.By, c.Percent.ToString(_localizer.Culture))
        : string.Empty;

    public bool HasRequestOtherClaim => RequestOtherClaimText.Length > 0;

    /// <summary>The request or the pack list changed: the strip and checkbox follow; the checkbox's default is set once per request.</summary>
    public void RefreshRequest()
    {
        var key = new RequestKey(_game.Id, Language);
        if (_takeKey != key)
        {
            _takeKey = key;
            TakeRequest = Request?.Claim is not { ByMe: false };
        }

        OnPropertyChanged(nameof(Request));
        OnPropertyChanged(nameof(ShowRequest));
        OnPropertyChanged(nameof(RequestStripText));
        OnPropertyChanged(nameof(TakeRequestText));
        OnPropertyChanged(nameof(RequestOtherClaimText));
        OnPropertyChanged(nameof(HasRequestOtherClaim));
    }

    // ---------- Title and language ----------

    /// <summary>
    /// The form translates only the new and changed strings on top of the installed pack a game update broke (task 56):
    /// such a pack exists and has strings to build on.
    /// </summary>
    public bool IsUpdateMode => _update is not null && !_baseUnusable;

    /// <summary>The title before the quality button: "Create a" / "Translate the new strings at".</summary>
    public string FormTitle => _localizer[IsUpdateMode ? nameof(Strings.Gen_Update_Title_Before) : nameof(Strings.Gen_Title_Before)];

    /// <summary>The title between the quality and the language buttons: "translation into" / "quality into".</summary>
    public string FormTitleAfter => _localizer[IsUpdateMode ? nameof(Strings.Gen_Update_Title_After) : nameof(Strings.Gen_Title_After)];

    public bool HasFormTitle => FormTitle.Length > 0;

    public bool HasFormTitleAfter => FormTitleAfter.Length > 0;

    // ---------- Quality (decided 2026-11-13, design §6a) ----------

    /// <summary>The mode popover's rows: Quick, Balanced (the default every time), Thorough.</summary>
    public IReadOnlyList<GenerationQualityOption> QualityOptions { get; }

    /// <summary>"Balanced": the mode button.</summary>
    public string QualityName => GenerationQualityTexts.Name(Quality, _localizer);

    public string QualityIcon => GenerationQualityTexts.Icon(Quality);

    /// <summary>"Translates with Sonnet" for the selected agent.</summary>
    public string QualityModelLine => GenerationQualityTexts.ModelLine(Quality, SelectedAgent?.AgentId, _localizer);

    /// <summary>The web lookup checkbox: Thorough only.</summary>
    public bool ShowWebLookup => Quality == GenerationQuality.Thorough && SelectedAgent?.CanSearchWeb != false;

    /// <summary><c>Compare modes</c>: the dialog with every quality side by side.</summary>
    public IRelayCommand CompareQualitiesCommand { get; }

    /// <summary>The estimate at the chosen quality (the toolkit reads the game once; the quality only changes the cost).</summary>
    private GenerationEstimate? Work => _estimate?.Work.At(Quality);

    /// <summary>An update keeps its pack's language.</summary>
    public bool CanPickLanguage => !IsUpdateMode;

    // ---------- Reader: what reads the game (the toolkit of any engine, or the agent's own code) ----------

    /// <summary>The reader popover's rows: every toolkit engine, then the agent's own code.</summary>
    public IReadOnlyList<GenerationReaderOption> ReaderOptions { get; }

    /// <summary>An update reads the game as its base pack did.</summary>
    public bool CanPickReader => !IsUpdateMode;

    /// <summary>The reader the job will use: the player's pick, else the detected engine's tool, else the agent's own code.</summary>
    private string Reader => _reader ?? DefaultReader;

    private string DefaultReader => _detected is { } kind && GameReader.Resolve(_tools, kind, null).Tool is { } tool
        ? tool.Id
        : GenerationOptions.AgentReader;

    private GenerationReaderOption? SelectedReader => ReaderOptions.FirstOrDefault(o => o.Id == Reader);

    /// <summary>"Unity toolkit" / "AI's own code": the reader button; empty while the engine isn't known yet.</summary>
    public string ReaderName => _reader is null && _detected is null && !IsEstimated ? string.Empty
        : SelectedReader is { } r ? r.Name : string.Empty;

    public string? ReaderBrandKey => SelectedReader?.BrandKey;

    public bool HasReaderBrand => ReaderBrandKey is not null;

    public string ReaderIcon => SelectedReader?.Icon ?? "IconBox";

    /// <summary>"Based on the installed «Фонарщики» rev 3: the new revision keeps its translations."</summary>
    public string UpdateBannerText => _update is { } u ? _localizer.Format(nameof(Strings.Gen_Update_Banner), u.Title, u.Revision) : string.Empty;

    /// <summary>"New: 12 · Changed: 3 · Kept: 1,180 · Removed: 2", once estimated.</summary>
    public string UpdateDiffText => _estimate?.Update is { } d
        ? _localizer.Format(
            nameof(Strings.Gen_Update_Diff),
            d.Added.Count.ToString("N0", _localizer.Culture),
            d.Changed.Count.ToString("N0", _localizer.Culture),
            d.Unchanged.Count.ToString("N0", _localizer.Culture),
            d.Removed.Count.ToString("N0", _localizer.Culture))
        : string.Empty;

    public bool HasUpdateDiff => UpdateDiffText.Length > 0;

    /// <summary>"Start generation" / "Translate new strings".</summary>
    public string StartText => _localizer[IsUpdateMode ? nameof(Strings.Game_Action_TranslateNew) : nameof(Strings.Gen_Start)];

    /// <summary>The language the pack will be in (exact tag); the page's target until the player picks another.</summary>
    public string Language { get; private set; }

    /// <summary>"Русский".</summary>
    public string LanguageName => LanguageNames.Native(Language);

    /// <summary>The popover's languages matching <see cref="LanguageQuery"/>: those with packs of this game first, then by name.</summary>
    public IReadOnlyList<PackLanguageOption> LanguageOptions =>
        [.. _languages.Where(l => LanguageQuery.Trim().Length == 0
            || TextSearch.Matches(l.Name, LanguageQuery.Trim())
            || TextSearch.Matches(l.EnglishName, LanguageQuery.Trim())
            || TextSearch.Matches(l.Tag, LanguageQuery.Trim()))];

    public bool HasNoLanguageMatch => LanguageOptions.Count == 0;

    // ---------- Estimate tiles ----------

    public bool IsEstimating => EstimateState == EstimateState.Estimating;

    public bool IsEstimated => EstimateState == EstimateState.Done;

    public bool IsEstimateFailed => EstimateState == EstimateState.Failed;

    /// <summary>The estimate is a guess from file sizes (the toolkit didn't read the strings): numbers get "≈".</summary>
    private bool IsGuess => _estimate is { Work.Basis: EstimateBasis.FileSizes };

    private string Approx => IsGuess ? "≈ " : string.Empty;

    /// <summary>"12,384".</summary>
    public string StringsValue => _estimate is { } e ? Approx + e.Work.Text.Strings.ToString("N0", _localizer.Culture) : "—";

    /// <summary>"strings · 180,412 words", or "rough guess from file sizes".</summary>
    public string StringsDetail => _estimate is not { } e ? string.Empty
        : IsGuess ? _localizer[nameof(Strings.Gen_Tile_Guess)]
        : _localizer.Plural(nameof(Strings.Gen_Tile_Words_One), e.Work.Text.Words, e.Work.Text.Words.ToString("N0", _localizer.Culture));

    /// <summary>"3–5 h", "35–80 min".</summary>
    public string TimeValue => Work is { } w ? Approx + FormatTime(w.TimeLow, w.TimeHigh, _localizer) : "—";

    /// <summary>"1–2" days of an entry-level plan's limits.</summary>
    public string LimitsValue => Work is { } w ? Approx + FormatRange(w.LimitDaysLow, w.LimitDaysHigh, _localizer.Culture) : "—";

    /// <summary>Why the size couldn't be estimated (or the update's base pack couldn't be read).</summary>
    public string EstimateErrorText => _baseError is { } baseError && _update is { } u
        ? _localizer.Format(nameof(Strings.Gen_Update_BaseFailed), u.Title, u.Revision, baseError)
        : _estimateError is { } error ? _localizer.Format(nameof(Strings.Gen_Estimate_Failed), error) : string.Empty;

    public IRelayCommand RetryEstimateCommand { get; }

    // ---------- Agents ----------

    /// <summary>The agents, then the player's own models.</summary>
    public System.Collections.ObjectModel.ObservableCollection<GenerationAgentChoice> Agents { get; } = [];

    /// <summary>The grid's tiles: <see cref="Agents"/>, and the add-a-model tile while the player has none.</summary>
    public System.Collections.ObjectModel.ObservableCollection<object> AgentTiles { get; } = [];

    public GenerationAgentChoice? SelectedAgent => Agents.FirstOrDefault(a => a.IsSelected);

    private readonly GenerationAddModelTile _addModelTile;

    /// <summary>Cards follow Settings → AI agents → <em>Your models</em>: added, removed (a removed selected one gives way to the default).</summary>
    private void SyncModelCards()
    {
        var models = _agents.Models;
        foreach (var gone in Agents.OfType<GenerationModelCard>().Where(c => !models.Contains(c.Row)).ToList())
        {
            gone.StateChanged -= OnAgentStateChanged;
            gone.Close();
            Agents.Remove(gone);
        }

        foreach (var row in models.Where(r => !Agents.OfType<GenerationModelCard>().Any(c => c.Row == r)))
        {
            var card = new GenerationModelCard(row, Pick);
            card.StateChanged += OnAgentStateChanged;
            Agents.Add(card);
        }

        AgentTiles.Clear();
        foreach (var agent in Agents)
        {
            AgentTiles.Add(agent);
        }

        if (models.Count == 0)
        {
            AgentTiles.Add(_addModelTile);
        }

        // In the constructor the form picks its agent later, once everything it reads is there.
        if (SelectedAgent is null && QualityOptions is not null)
        {
            _agentPicked = false;
            SelectDefaultAgent();
        }
    }

    private void OnModelsChanged(object? sender, EventArgs e) => _ui.Post(SyncModelCards);

    /// <summary>The add tile: <em>Add model</em>, and the new model chosen once saved.</summary>
    private void AddModel() => _agents.AddModel(saved => _ui.Post(() =>
    {
        SyncModelCards();
        if (Agents.FirstOrDefault(a => a.AgentId == saved.Id) is { } card)
        {
            Pick(card);
        }
    }));

    // ---------- Checks ----------

    public IReadOnlyList<GenerationCheckViewModel> Checks =>
    [
        .. OfficialCheck(), EngineCheck(), DiskCheck(), AgentCheck(), new(GenerationCheckState.Ok, _localizer[nameof(Strings.Gen_Check_NoAntiCheat)]),
    ];

    /// <summary>The game's own languages (task 80): a warning line when it already ships the form's language. Set by the page.</summary>
    public OfficialLanguages? Official
    {
        get => _official;
        set
        {
            if (value?.SameAs(_official) == true || value == _official)
            {
                return;
            }

            _official = value;
            OnPropertyChanged(nameof(Checks));
        }
    }

    private OfficialLanguages? _official;

    /// <summary>"Русский is already in the game (interface, subtitles): your AI translation replaces its text." Not a blocker.</summary>
    private IEnumerable<GenerationCheckViewModel> OfficialCheck()
    {
        if (_official?.TextIn(Language) is { } here)
        {
            yield return new(GenerationCheckState.Warning, _localizer.Format(
                nameof(Strings.Gen_Check_Official), LanguageName, ViewModels.Library.OfficialLanguageTexts.Levels(here, _official.Source, _localizer)));
        }
    }

    // ---------- Start ----------

    /// <summary>Why <c>Start generation</c> is off, or <c>null</c>.</summary>
    public GenerationStartBlock? StartBlock => GenerationStartRules.Resolve(new GenerationStartInputs(
        _game.IsAvailable,
        SelectedAgent?.IsReady == true,
        EstimateState,
        _estimate?.Space.IsEnough == true,
        _starting,
        NeedsScripts: !IsUpdateMode && Reader == GenerationOptions.AgentReader,
        AgentWritesScripts: SelectedAgent?.CanWriteScripts != false,
        JobOpen: ShowForm && _jobs.FindOpen(_game.Id) is not null));

    public bool CanStart => StartBlock is null;

    /// <summary>The reason under the button; empty when it is on.</summary>
    public string StartBlockText => StartBlock switch
    {
        GenerationStartBlock.Starting => _localizer[nameof(Strings.Gen_Start_Starting)],
        GenerationStartBlock.JobOpen => _localizer[nameof(Strings.Gen_Start_JobOpen)],
        GenerationStartBlock.GameUnavailable => _localizer[nameof(Strings.Gen_Start_GameUnavailable)],
        GenerationStartBlock.AgentNotReady => _localizer.Format(nameof(Strings.Gen_Start_AgentNotReady), SelectedAgent?.Name),
        GenerationStartBlock.Estimating => _localizer[nameof(Strings.Gen_Start_Estimating)],
        GenerationStartBlock.EstimateFailed => _localizer[nameof(Strings.Gen_Start_EstimateFailed)],
        GenerationStartBlock.NotEnoughDisk => _localizer[nameof(Strings.Gen_Start_NotEnoughDisk)],
        GenerationStartBlock.AgentCantWriteReader => _localizer.Format(nameof(Strings.Gen_Start_ModelNeedsToolkit), SelectedAgent?.Name),
        _ => string.Empty,
    };

    public bool HasStartBlock => StartBlock is not null;

    public bool HasStartError => StartError.Length > 0;

    public IAsyncRelayCommand StartCommand { get; }

    // ---------- Progress (task 53) ----------

    /// <summary>How often the card reads <c>progress.json</c> and the log again while the job runs.</summary>
    public static readonly TimeSpan DetailsInterval = TimeSpan.FromSeconds(2);

    /// <summary>The longest validator list shown inline.</summary>
    public const int MaxWarningRows = 200;

    public bool IsRunning => Job?.Status == GenerationJobStatus.Running;

    /// <summary>Resume (paused, interrupted), Retry stage (failed) or Continue (waiting for review) can run now.</summary>
    public bool CanResume => !_acting && Job?.Status is GenerationJobStatus.Paused or GenerationJobStatus.Interrupted
        or GenerationJobStatus.Failed or GenerationJobStatus.WaitingForReview;

    public int Percent => Job is { } job ? GenerationProgress.Of(job).Percent : 0;

    /// <summary>"42%".</summary>
    public string PercentText => _localizer.Format(nameof(Strings.Game_Tab_Percent), Percent);

    /// <summary>The bar is striped while the job doesn't run.</summary>
    public bool IsBarPaused => Job is not null && !IsRunning;

    /// <summary>"Translating", "Building the glossary"; "Translation ready" once completed.</summary>
    public string ProgressTitle => Job switch
    {
        null => string.Empty,
        { Stage: GenerationStage.Done } => _localizer[nameof(Strings.Gen_Progress_Completed)],
        { } job => GenerationTexts.StageName(job.Stage, _localizer),
    };

    /// <summary>"Chunk 327 of 800 · ≈ 2 h 10 min left" (the ETA only while it runs); the stage's line otherwise; "Stopped" when it failed (the banner above says why and retries).</summary>
    public string ProgressDetail
    {
        get
        {
            if (Job is not { } job)
            {
                return string.Empty;
            }

            if (job.Status == GenerationJobStatus.Failed)
            {
                return _localizer[nameof(Strings.Gen_Progress_Sub_Failed)];
            }

            var counters = job.Counters;
            var line = job.Stage switch
            {
                GenerationStage.Translate when counters.Chunks > 0 => _localizer.Format(
                    nameof(Strings.Gen_Progress_Counter_Chunks), Math.Min(counters.ChunksDone + 1, counters.Chunks), counters.Chunks),
                GenerationStage.Setup => _localizer[nameof(Strings.Gen_Progress_Sub_Setup)],
                GenerationStage.Extract => _localizer[nameof(Strings.Gen_Progress_Sub_Extract)],
                GenerationStage.Study => _localizer[job.Options.WebLookup ? nameof(Strings.Gen_Progress_Sub_StudyWeb) : nameof(Strings.Gen_Progress_Sub_Study)],
                GenerationStage.Glossary => _localizer[nameof(Strings.Gen_Progress_Sub_Glossary)],
                GenerationStage.Build => _localizer[nameof(Strings.Gen_Progress_Sub_Build)],
                _ => _localizer.Format(nameof(Strings.Gen_Progress_Detail), LanguageNames.Native(job.Language), AgentName),
            };
            return IsRunning && GenerationProgress.Of(job).Remaining is { } left && left > TimeSpan.Zero
                ? _localizer.Format(nameof(Strings.Gen_Progress_Eta), line, GenerationTexts.Duration(left, _localizer))
                : line;
        }
    }

    /// <summary>The job's agent ("Claude Code").</summary>
    public string AgentName => Job is { } job ? AgentInfo.Of(job.Agent).Name : string.Empty;

    /// <summary>"Thorough · Opus": the job's quality and model next to the stage name.</summary>
    public string QualityChip => Job is { } job ? GenerationQualityTexts.Chip(job.Options.Quality, job.Agent, _localizer) : string.Empty;

    public string QualityChipIcon => GenerationQualityTexts.Icon(Job?.Options.Quality ?? GenerationQuality.Balanced);

    public bool ShowPause => IsRunning;

    public bool ShowResume => Job?.Status is GenerationJobStatus.Paused or GenerationJobStatus.Interrupted;

    /// <summary>
    /// The stage failed because the agent's sandbox can't start here and the player hasn't allowed running without it:
    /// Retry becomes <c>Run without sandbox</c>, which asks first.
    /// </summary>
    public bool NeedsUnsandboxedConsent => Job is { Status: GenerationJobStatus.Failed, Failure.Kind: GenerationFailureKind.SandboxUnavailable, Options.Unsandboxed: false };

    public IRelayCommand PauseCommand { get; }

    /// <summary>Resume, Resume now, Retry stage (and Continue to translation, after the review's saves): the job goes on (<see cref="GenerationService.ResumeAsync"/>).</summary>
    public IAsyncRelayCommand ResumeCommand { get; }

    /// <summary>Opens the cancel dialog (Keep progress / Delete the job's files / Back).</summary>
    public IRelayCommand CancelCommand { get; }

    /// <summary>The job's log, the failure's reason and message (and Retry stage when it failed).</summary>
    public IRelayCommand DetailsCommand { get; }

    /// <summary>Why the last Resume / Cancel didn't happen.</summary>
    public bool HasActionError => ActionError.Length > 0;

    // ---------- Banner ----------

    public GenerationBanner Banner => Job switch
    {
        { Status: GenerationJobStatus.Paused, PauseReason: GenerationPauseReason.Limit } => GenerationBanner.Limit,
        { Status: GenerationJobStatus.Paused } => GenerationBanner.Paused,
        { Status: GenerationJobStatus.Interrupted } => GenerationBanner.Interrupted,
        { Status: GenerationJobStatus.Failed } => GenerationBanner.Failed,
        { Status: GenerationJobStatus.WaitingForReview } => GenerationBanner.Review,
        _ => GenerationBanner.None,
    };

    public bool HasBanner => Banner != GenerationBanner.None;

    /// <summary>Teal: paused (the limit or the player).</summary>
    public bool IsBannerGen => Banner is GenerationBanner.Limit or GenerationBanner.Paused;

    /// <summary>Amber: interrupted, waiting for review.</summary>
    public bool IsBannerWarn => Banner is GenerationBanner.Interrupted or GenerationBanner.Review;

    /// <summary>Red: a failed stage.</summary>
    public bool IsBannerBad => Banner == GenerationBanner.Failed;

    public string BannerIcon => Banner switch
    {
        GenerationBanner.Limit or GenerationBanner.Paused => "IconPause",
        GenerationBanner.Interrupted => "IconAlert",
        GenerationBanner.Failed => "IconXCircle",
        _ => "IconPencil",
    };

    /// <summary>"Your agent subscription limit was reached.", "Stage Build &amp; test failed."…</summary>
    public string BannerTitle => Banner switch
    {
        GenerationBanner.Limit => _localizer[nameof(Strings.Gen_Banner_Limit)],
        GenerationBanner.Paused => _localizer[nameof(Strings.Gen_Banner_Paused)],
        GenerationBanner.Interrupted => _localizer[nameof(Strings.Gen_Banner_Interrupted)],
        GenerationBanner.Failed => _localizer.Format(nameof(Strings.Gen_Banner_Failed), GenerationTexts.StepName(Job?.Failure?.Stage ?? Job!.Stage, _localizer)),
        GenerationBanner.Review => _localizer[nameof(Strings.Gen_Banner_Review)],
        _ => string.Empty,
    };

    /// <summary>"The job resumes automatically at ~18:00.", "Progress is saved: resume from stage Translate, chunk 312 of 800."…</summary>
    public string BannerText => Banner switch
    {
        GenerationBanner.Limit when Job?.ResumeAt is { } at => _localizer.Format(nameof(Strings.Gen_Banner_LimitAt), GenerationTexts.ClockTime(at, _time, _localizer)),
        GenerationBanner.Limit => _localizer[nameof(Strings.Gen_Banner_LimitSoon)],
        GenerationBanner.Paused => _localizer[nameof(Strings.Gen_Banner_PausedText)],
        GenerationBanner.Interrupted => ResumeFrom(Job!),
        GenerationBanner.Failed => GenerationTexts.Failure(Job!.Failure ?? new GenerationFailure(Job.Stage, GenerationFailureKind.Unexpected, string.Empty), AgentName, _localizer),
        GenerationBanner.Review => _localizer[nameof(Strings.Gen_Banner_ReviewText)],
        _ => string.Empty,
    };

    /// <summary>"Resume now" (limit), "Resume", "Retry stage", "Continue to translation".</summary>
    public string BannerActionText => _localizer[Banner switch
    {
        GenerationBanner.Limit => nameof(Strings.Gen_Action_ResumeNow),
        GenerationBanner.Failed when NeedsUnsandboxedConsent => nameof(Strings.Gen_Action_RunUnsandboxed),
        GenerationBanner.Failed => nameof(Strings.Gen_Action_Retry),
        GenerationBanner.Review => nameof(Strings.Gen_Action_ContinueTranslation),
        _ => nameof(Strings.Gen_Action_Resume),
    }];

    public string BannerActionIcon => Banner switch
    {
        GenerationBanner.Failed => "IconRefresh",
        GenerationBanner.Review => "IconChevronRight",
        _ => "IconPlay",
    };

    /// <summary><c>Details</c> on a failed stage's banner.</summary>
    public bool ShowBannerDetails => Banner == GenerationBanner.Failed;

    /// <summary>The banner's action (Resume, Retry stage…); none for the review, whose card has its own buttons.</summary>
    public bool ShowBannerAction => Banner is not GenerationBanner.None and not GenerationBanner.Review;

    // ---------- Just translated ----------

    /// <summary>The Translate stage's last strings (or the last ones before it stopped).</summary>
    public bool ShowRecent => Job?.Stage == GenerationStage.Translate && Recent.Count > 0;

    /// <summary>"Just translated" with a blinking dot while it runs, else "Last translated".</summary>
    public string RecentTitle => _localizer[IsRunning ? nameof(Strings.Gen_Recent_Title) : nameof(Strings.Gen_Recent_TitleStopped)];

    public IReadOnlyList<GenerationRecentRow> Recent => [.. _details.Progress.Recent.Select(r =>
        new GenerationRecentRow(r.Key, r.Original, r.Translation, r.Warning is { } rule ? GenerationTexts.Rule(rule, _localizer) : null))];

    // ---------- Build & test ----------

    /// <summary>The Build stage's current step, while the stage runs or waits (not once it failed: the banner tells what happened).</summary>
    public bool ShowBuild => Job is { Stage: GenerationStage.Build, Status: not GenerationJobStatus.Failed };

    /// <summary>"Rebuilding the game files", "Launching the test build", the agent repairing a crash…</summary>
    public string BuildStepText => _details.Progress.Build switch
    {
        { Step: BuildStep.Repairing, RepairRuns: > 0 and var run } => _localizer.Format(nameof(Strings.Gen_Build_RepairRun), run, BuildRepair.MaxTestRuns),
        { Step: BuildStep.Narrowing } narrowing => _localizer.Format(nameof(Strings.Gen_Build_Narrowing), Math.Max(1, narrowing.RepairRuns), TestRunBisect.DefaultMaxRuns),
        _ => _localizer[(_details.Progress.Build?.Step ?? BuildStep.Checking) switch
        {
            BuildStep.Rebuilding => nameof(Strings.Gen_Build_Rebuilding),
            BuildStep.Fonts => nameof(Strings.Gen_Build_Fonts),
            BuildStep.TestRun => nameof(Strings.Gen_Build_TestRun),
            BuildStep.Repairing => nameof(Strings.Gen_Build_Repairing),
            BuildStep.Packing => nameof(Strings.Gen_Build_Packing),
            _ => nameof(Strings.Gen_Build_Checking),
        }],
    };

    /// <summary>"Fonts: “Orbitron” lack letters of the translation; Noto Sans (OFL) is used instead."</summary>
    public string BuildFontNote => _details.Progress.Build is { SwappedFonts: { Count: > 0 } fonts, Replacement: { } replacement }
        ? _localizer.Format(nameof(Strings.Gen_Build_FontSwap), string.Join(", ", fonts.Select(f => $"“{f}”")), replacement)
        : string.Empty;

    public bool HasBuildFontNote => BuildFontNote.Length > 0;

    /// <summary>While the test run runs: the game opens on the screen (the untranslated one first), don't close it.</summary>
    public bool ShowTestRunNote => _details.Progress.Build?.Step == BuildStep.TestRun && IsRunning;

    // ---------- Validator ----------

    public int WarningCount => _details.Progress.Warnings.Count;

    public bool HasWarnings => WarningCount > 0;

    /// <summary>"2 validator warnings", "No validator warnings".</summary>
    public string WarningCountText => HasWarnings
        ? _localizer.Plural(nameof(Strings.Gen_Validator_Count_One), WarningCount, WarningCount.ToString("N0", _localizer.Culture))
        : _localizer[nameof(Strings.Gen_Validator_None)];

    public string WarningsToggleText => _localizer[IsWarningsOpen ? nameof(Strings.Gen_Validator_Hide) : nameof(Strings.Gen_Validator_Show)];

    /// <summary>The list under the box (at most <see cref="MaxWarningRows"/>, newest last).</summary>
    public IReadOnlyList<GenerationWarningRow> Warnings => [.. _details.Progress.Warnings.TakeLast(MaxWarningRows)
        .Select(w => new GenerationWarningRow(w.Key, GenerationTexts.Rule(w.Rule, _localizer), w.Original, w.Translation))];

    public bool ShowWarnings => IsWarningsOpen && HasWarnings;

    public IRelayCommand ToggleWarningsCommand { get; }

    // ---------- Agent limit ----------

    /// <summary>"Claude Code limit".</summary>
    public string LimitTitle => _localizer.Format(nameof(Strings.Gen_Limit_Title), AgentName);

    /// <summary>Paused by the limit: the box says "reached".</summary>
    public bool IsLimitReached => Banner == GenerationBanner.Limit;

    /// <summary>The agent reported its usage, or the limit stopped the job.</summary>
    public bool HasLimit => IsLimitReached || _details.Progress.Limit is not null;

    /// <summary>"~45% used", "reached".</summary>
    public string LimitValue => IsLimitReached ? _localizer[nameof(Strings.Gen_Limit_Reached)]
        : _details.Progress.Limit is { } limit ? _localizer.Format(nameof(Strings.Gen_Limit_Used), (int)Math.Round(limit.Used * 100))
        : string.Empty;

    public double LimitPercent => IsLimitReached ? 100 : Math.Round((_details.Progress.Limit?.Used ?? 0) * 100);

    /// <summary>"Current 5-hour window, as the agent reports it", "Resets at ~18:00", or that the agent doesn't report it.</summary>
    public string LimitNote => IsLimitReached && Job?.ResumeAt is { } at
        ? _localizer.Format(nameof(Strings.Gen_Limit_Resets), GenerationTexts.ClockTime(at, _time, _localizer))
        : _details.Progress.Limit?.Window switch
        {
            null when !HasLimit => _localizer.Format(nameof(Strings.Gen_Limit_Unknown), AgentName),
            "five_hour" => _localizer[nameof(Strings.Gen_Limit_FiveHour)],
            "seven_day" => _localizer[nameof(Strings.Gen_Limit_SevenDay)],
            _ => _localizer[nameof(Strings.Gen_Limit_Window)],
        };

    // ---------- Agent activity ----------

    /// <summary>The end of the job's log, times in the player's zone.</summary>
    public string LogText => _details.Log.Count == 0
        ? _localizer[nameof(Strings.Gen_Log_Empty)]
        : string.Join(Environment.NewLine, _details.Log.Select(LocalLine));

    public IRelayCommand ToggleLogCommand { get; }

    /// <summary>Reads <c>progress.json</c> and the log of the game's job again (off the UI thread) and shows them.</summary>
    public async Task RefreshDetailsAsync()
    {
        var game = _game.Id;
        var details = await Task.Run(() => _jobs.ReadDetails(game)).ConfigureAwait(false);
        _ui.Post(() =>
        {
            _details = details;
            RaiseDetails();
        });
    }

    /// <summary>Called when the tab is shown: estimates the game once and checks the agents again.</summary>
    public void Activate()
    {
        if (!_activated)
        {
            _activated = true;
            if (ShowForm)
            {
                Estimate();
            }
        }

        if (ShowForm)
        {
            _ = _agents.CheckAllAsync();
        }
        else
        {
            FollowDetails();
        }
    }

    /// <summary>The page's game, target language, job and installed pack changed (catalog, settings, a job event, an install).</summary>
    public void Update(Game game, string language, UpdateCandidate? update = null)
    {
        var folderChanged = game.InstallPath != _game.InstallPath || game.IsAvailable != _game.IsAvailable;
        update = _updateBases is null ? null : update;
        if (update != _update)
        {
            _update = update;
            _base = null;
            _baseUnusable = false;
            folderChanged = true;
        }

        _game = game;
        if (Language == _target || _update is not null)
        {
            Language = language;
        }

        _target = language;
        var hadJob = !ShowForm;
        SyncConversation();
        BuildLanguages();
        Steps = BuildSteps();
        SyncReview();
        if (_activated && ShowForm && (folderChanged || hadJob))
        {
            // Back to the form (the job was cancelled): the estimate and the agents again.
            Estimate();
            _ = _agents.CheckAllAsync();
        }
        else if (folderChanged)
        {
            _estimateStale = true;
        }

        RaiseAll();
        FollowDetails();
    }

    /// <summary>The UI language changed.</summary>
    public void RefreshTexts()
    {
        Steps = BuildSteps();
        SyncQualityOptions();
        SyncReaderOptions();
        Review?.RefreshTexts();
        Result?.RefreshTexts();
        SyncRows(_jobs.Conversations(_game.Id));
        foreach (var card in Agents)
        {
            card.RefreshTexts();
        }

        RaiseAll();
    }

    public void Close()
    {
        _closed.Cancel();
        _install.Changed -= OnInstallChanged;
        if (_fixes is not null)
        {
            _fixes.Changed -= OnFixChanged;
            _fixes.Progressed -= OnFixProgressed;
            _fixes.LimitsChanged -= OnLimitsChanged;
        }

        _agents.ModelsChanged -= OnModelsChanged;
        foreach (var card in Agents)
        {
            card.StateChanged -= OnAgentStateChanged;
            card.Close();
        }
    }

    /// <summary>"3–5 h" (hours, one decimal under 10) or "35–80 min" when it is under an hour; one value when both round the same.</summary>
    public static string FormatTime(TimeSpan low, TimeSpan high, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        if (high < TimeSpan.FromHours(1))
        {
            var range = FormatRange(Math.Max(1, Math.Round(low.TotalMinutes)), Math.Max(1, Math.Round(high.TotalMinutes)), localizer.Culture);
            return localizer.Format(nameof(Strings.Gen_Tile_Minutes), range);
        }

        return localizer.Format(nameof(Strings.Gen_Tile_Hours), FormatRange(low.TotalHours, high.TotalHours, localizer.Culture));
    }

    /// <summary>
    /// "0.6–1.3", "3–5", "12–20": one decimal under 10, whole numbers above; one value when both round the same; "≤ 0.1"
    /// when the low end rounds to nothing.
    /// </summary>
    public static string FormatRange(double low, double high, CultureInfo culture)
    {
        var a = Number(low, culture);
        var b = Number(Math.Max(high, 0.1), culture);
        return low < 0.05 ? $"≤ {b}" : a == b ? a : $"{a}–{b}";

        static string Number(double value, CultureInfo culture) => value < 10
            ? value.ToString("0.#", culture)
            : Math.Round(value).ToString("N0", culture);
    }

    partial void OnLanguageQueryChanged(string value)
    {
        OnPropertyChanged(nameof(LanguageOptions));
        OnPropertyChanged(nameof(HasNoLanguageMatch));
    }

    partial void OnEstimateStateChanged(EstimateState value)
    {
        RetryEstimateCommand.NotifyCanExecuteChanged();
        SyncQualityOptions();
        RaiseAll();
    }

    // ---------- Reference packs: the registry's confirmed translations of the game (decided 2026-11-16) ----------

    /// <summary>"Use published translations as reference": on by default, shown only when a pack qualifies.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowReferencesPatchNote))]
    private bool _useReferences = true;

    private IReadOnlyList<ReferencePack> _referencePacks = [];
    private string? _referencesLanguage;
    private int _referencesRun;
    private bool _referenceReaderApplied;

    /// <summary>The checkbox: some confirmed translation of the game can be a reference.</summary>
    public bool ShowReferences => _referencePacks.Count > 0;

    /// <summary>"English, Українська: confirmed by players; the AI uses them as hints and translates from the original."</summary>
    public string ReferencesDetail => _referencePacks.Count == 0 ? string.Empty
        : _localizer.Format(nameof(Strings.Gen_References_Detail), string.Join(", ", _referencePacks.Select(p => LanguageNames.Native(p.Manifest.Language))))
            + (Core.Registry.ReferenceFetcher.PatchBytes(_referencePacks) is > 0 and var bytes
                ? " " + _localizer.Format(nameof(Strings.Gen_References_Download), AddGameText.FormatSize(_localizer, bytes))
                : string.Empty);

    /// <summary>Every reference is a binary patch (the AI's own code read the game) while the toolkit is to read it.</summary>
    public bool ShowReferencesPatchNote => UseReferences && _referencePacks.Count > 0
        && _referencePacks.All(p => p.Manifest.Patch is not null) && Reader != GenerationOptions.AgentReader;

    /// <summary>Loads the references for the form's language once per language (a cached pack isn't downloaded again).</summary>
    private void LoadReferences()
    {
        if (_referencesLanguage == Language)
        {
            return;
        }

        _referencesLanguage = Language;
        var run = ++_referencesRun;
        var language = Language;
        var game = _game;
        _ = Task.Run(async () =>
        {
            IReadOnlyList<ReferencePack> packs;
            try
            {
                packs = await _jobs.LoadReferencesAsync(game, language, _closed.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            _ui.Post(() =>
            {
                if (run != _referencesRun)
                {
                    return;
                }

                _referencePacks = packs;
                ApplyReferenceReader();
                OnPropertyChanged(nameof(ShowReferences));
                OnPropertyChanged(nameof(ReferencesDetail));
                OnPropertyChanged(nameof(ShowReferencesPatchNote));
            });
        });
    }

    /// <summary>
    /// When the toolkit found no tool for the game but a reference was rebuilt by one of its tools, that tool reads the
    /// game (preselected once, as if the player picked it; the estimate runs again).
    /// </summary>
    private void ApplyReferenceReader()
    {
        if (_referenceReaderApplied || _reader is not null || IsUpdateMode || EstimateState != EstimateState.Done
            || DefaultReader != GenerationOptions.AgentReader
            || new ReferenceSet(_referencePacks).Recipe?.Tool is not { } tool
            || ReaderOptions.FirstOrDefault(o => o.Id == tool) is not { IsAvailable: true })
        {
            return;
        }

        _referenceReaderApplied = true;
        _logger.LogInformation("Generation for {Game}: the {Tool} toolkit preselected, as a reference pack was made with it", _game.Id, tool);
        _reader = tool;
        SyncReaderOptions();
        Estimate();
    }

    private void Estimate()
    {
        LoadReferences();
        _estimateStale = false;
        var run = ++_estimateRun;
        _estimate = null;
        _estimateError = null;
        _baseError = null;
        EstimateState = EstimateState.Estimating;
        _ = EstimateAsync(run);
    }

    private async Task EstimateAsync(int run)
    {
        GenerationSizeEstimate? estimate = null;
        string? error = null;
        string? baseError = null;
        var baseLoad = _base;
        var unusable = _baseUnusable;
        try
        {
            if (_update is not null && _updateBases is not null && !unusable && baseLoad?.Base is null)
            {
                baseLoad = await _updateBases.LoadAsync(_game, Language, _closed.Token);
                unusable = baseLoad is null;
                baseError = baseLoad?.Problem is not null ? baseLoad.Detail ?? baseLoad.Problem.ToString() : null;
            }

            if (baseError is null)
            {
                estimate = await _estimates.EstimateAsync(_game, unusable ? null : baseLoad?.Base?.Strings, IsUpdateMode ? null : _reader, _closed.Token);
                _logger.LogInformation(
                    "Generation estimate for {Game}: {Strings} strings ({Source}{Update}), the job's files need {Needed} of {Free} free",
                    _game.Id,
                    estimate.Work.Text.Strings,
                    estimate.Source,
                    estimate.Update is { } d ? $", update: {d.Added.Count} new, {d.Changed.Count} changed, {d.Removed.Count} removed" : "",
                    estimate.Space.NeededBytes,
                    estimate.Space.FreeBytes);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Couldn't estimate the generation for {Game}", _game.Id);
            error = e.Message;
        }

        _ui.Post(() =>
        {
            if (run != _estimateRun)
            {
                return;
            }

            _base = baseLoad;
            _baseUnusable = unusable;
            _baseError = baseError;
            _estimate = estimate;
            if (estimate is not null && _reader is null && estimate.Engine.Engine != GameEngine.Unknown)
            {
                // Read the way the job would by default: the engine it found is the detected one.
                _detected = estimate.Engine;
            }

            SyncReaderOptions();
            _estimateError = error;
            EstimateState = estimate is null ? EstimateState.Failed : EstimateState.Done;
            ApplyReferenceReader();
        });
    }

    private async Task StartAsync()
    {
        if (!CanStart || SelectedAgent is not { } agent || Work is not { } work)
        {
            return;
        }

        _starting = true;
        StartError = string.Empty;
        RaiseStart();
        var updateBase = IsUpdateMode ? _base?.Base : null;
        var options = new GenerationOptions(
            ReviewGlossary,
            Base: updateBase is null ? null : _base!.Reference,
            Quality: Quality,
            WebLookup: Quality == GenerationQuality.Thorough && WebLookup && agent.CanSearchWeb,
            Reader: IsUpdateMode ? null : _reader);
        var take = ShowRequest && TakeRequest ? Request?.Discussion : null;
        var references = UseReferences && _referencesLanguage == Language ? _referencePacks : null;
        var result = await _jobs.StartAsync(_game, Language, agent.AgentId, options, (work.TimeLow + work.TimeHigh) / 2, updateBase, references);
        _ui.Post(() =>
        {
            _starting = false;
            if (result.Job is { } started && take is not null)
            {
                _requests?.Take(started, take);
            }

            StartError = result.Problem switch
            {
                null => string.Empty,
                GenerationStartProblem.Blocked => _localizer[nameof(Strings.Gen_StartError_Blocked)],
                GenerationStartProblem.AlreadyExists => _localizer[nameof(Strings.Gen_StartError_Exists)],
                GenerationStartProblem.Disk => _localizer.Format(nameof(Strings.Gen_StartError_Disk), result.Detail),
                _ => _localizer.Format(nameof(Strings.Gen_StartError_Unexpected), result.Detail),
            };
            if ((result.Job ?? _jobs.FindOpen(_game.Id)) is { } shown)
            {
                (_shown, _shownId) = (Shown.Conversation, shown.Id);
            }

            SyncConversation();
            SyncReview();
            Steps = BuildSteps();
            RaiseAll();
            FollowDetails();
            ConversationOpened?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>The player pauses the running job (its step runs again on resume).</summary>
    private void Pause()
    {
        if (IsRunning)
        {
            _jobs.Pause(_game.Id);
        }
    }

    /// <summary>
    /// Resume, Resume now, Retry stage or Continue: the job goes on; a refusal shows under the controls. Run without
    /// sandbox (<see cref="NeedsUnsandboxedConsent"/>) asks first and goes on only when the player agrees.
    /// </summary>
    public async Task ResumeAsync()
    {
        if (_acting || Job is null)
        {
            return;
        }

        if (NeedsUnsandboxedConsent)
        {
            _dialogs.Show<ConfirmDialogViewModel>(new ConfirmRequest(
                _localizer[nameof(Strings.Gen_Unsandboxed_Title)],
                _localizer[nameof(Strings.Gen_Unsandboxed_Text)],
                _localizer[nameof(Strings.Gen_Action_RunUnsandboxed)],
                () => _ = ResumeAsync(allowUnsandboxed: true)));
            return;
        }

        await ResumeAsync(allowUnsandboxed: false);
    }

    private async Task ResumeAsync(bool allowUnsandboxed)
    {
        if (_acting || Job is null)
        {
            return;
        }

        _acting = true;
        ActionError = string.Empty;
        RaiseControls();
        var result = await _jobs.ResumeAsync(_game, allowUnsandboxed);
        _ui.Post(() =>
        {
            _acting = false;
            ActionError = ActionProblem(result);
            SyncConversation();
            Steps = BuildSteps();
            RaiseAll();
            FollowDetails();
        });
    }

    /// <summary>Continue to translation: waits for the glossary's edits to be saved, then the job goes on.</summary>
    private async Task ContinueAsync()
    {
        if (Review is { } review && !await review.FlushAsync())
        {
            return;
        }

        await ResumeAsync();
    }

    private void AskRegenerate()
    {
        if (Review is not { } review)
        {
            return;
        }

        var edited = review.EditedCount;
        _dialogs.Show<ConfirmDialogViewModel>(new ConfirmRequest(
            _localizer[nameof(Strings.Gen_Review_Regenerate_Title)],
            edited > 0
                ? _localizer.Plural(nameof(Strings.Gen_Review_Regenerate_Kept_One), edited, edited.ToString("N0", _localizer.Culture))
                : _localizer[nameof(Strings.Gen_Review_Regenerate_Text)],
            _localizer[nameof(Strings.Gen_Action_Regenerate)],
            () => _ = RegenerateAsync(),
            IsDestructive: false));
    }

    /// <summary>The agent drafts the glossary again (the player's edits kept); the progress card follows the Glossary stage.</summary>
    public async Task RegenerateAsync()
    {
        if (_acting || Job is null || Review is not { } review)
        {
            return;
        }

        _acting = true;
        ActionError = string.Empty;
        RaiseControls();
        await review.FlushAsync();
        var result = await _jobs.RegenerateGlossaryAsync(_game);
        _ui.Post(() =>
        {
            _acting = false;
            ActionError = ActionProblem(result);
            SyncConversation();
            Steps = BuildSteps();
            SyncReview();
            RaiseAll();
            FollowDetails();
        });
    }

    /// <summary>Shows the result of the shown conversation (the same card follows the pack's marks and the installed pack), none while its job is open.</summary>
    private void SyncResult()
    {
        if (_current?.Result is not { } result)
        {
            Result = null;
            return;
        }

        var installed = _localPacks.IsInstalled(result.Pack);
        if (Result is { } current && current.Result.Job.Id == result.Job.Id)
        {
            current.Update(result, installed, _install.IsBusy);
            return;
        }

        Result = new GenerationResultViewModel(result, installed, _install.IsBusy, _localizer, new GenerationResultActions(
            pack => _install.InstallLocalAsync(_game, pack, play: true),
            AskDiscard,
            _showInPacks,
            ShowNew,
            NotNow,
            Confirm), _publish(result.Pack));
    }

    /// <summary>
    /// An install started, moved on or ended (UI thread): the result's and the conversation's buttons follow. Only a
    /// start or an end changes them; an operation's progress (a report per file) is skipped, since rebuilding the
    /// conversation reads the job's fix files and every local pack from disk (Barony: 71 files froze the window).
    /// What the install changed comes through the installed record (<see cref="Update"/>).
    /// </summary>
    private void OnInstallChanged(object? sender, EventArgs e)
    {
        var busy = _install.IsBusy;
        if (busy == _installBusy)
        {
            return;
        }

        _installBusy = busy;
        if (Result is { } result)
        {
            result.Update(result.Result, _localPacks.IsInstalled(result.Pack), busy);
        }

        Fix?.Refresh();
    }

    private bool _installBusy;

    /// <summary><c>Discard</c>: asks, then deletes the local pack and the job's files; the start form comes back.</summary>
    private void AskDiscard(LocalPack pack) =>
        _dialogs.Show<ConfirmDialogViewModel>(new ConfirmRequest(
            _localizer[nameof(Strings.Gen_Result_Discard_Title)],
            _localizer.Format(nameof(Strings.Gen_Result_Discard_Text), pack.Manifest.Title),
            _localizer[nameof(Strings.Gen_Result_Discard)],
            () => _ = DiscardAsync(pack)));

    /// <summary>Deletes the result's pack and job files (after the player confirmed).</summary>
    public async Task DiscardAsync(LocalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ActionError = string.Empty;
        Pin(pack.Report.Job);
        if (_fixes is not null)
        {
            await _fixes.StopAsync(_game.Id, pack.Report.Job);
        }

        var result = await _jobs.DeleteLocalPackAsync(pack);
        _ui.Post(() =>
        {
            ActionError = ResultProblem(result);
            if (result.Succeeded)
            {
                _toasts.Show(new ToastViewModel(ToastTone.Ok, _localizer[nameof(Strings.Gen_Result_Toast_Discarded)], []));
            }

            Update(_game, _target, _update);
        });
    }

    /// <summary><c>Not now</c> on the share strip: hidden for the pack from now on; publishing stays in Packs → Mine.</summary>
    /// <summary>The player's answer to the test run's screenshot; "Not translated" also starts a request to the AI with it.</summary>
    private void Confirm(LocalPack pack, bool visible)
    {
        _localPacks.Confirm(pack, visible);
        if (!visible)
        {
            var shot = pack.Report.TestRun.Shot(TestRunShotKind.Translated) ?? pack.Report.TestRun.Shot(TestRunShotKind.Last);
            Fix?.AskAboutMissingTranslation(shot?.Path);
        }
    }

    private void NotNow(LocalPack pack)
    {
        _ = Task.Run(() => _localPacks.DismissShare(pack));
        _toasts.Show(new ToastViewModel(ToastTone.Info, _localizer[nameof(Strings.Gen_Result_Toast_NotNow)], []));
    }

    private string ResultProblem(GenerationActionResult result) => result.Problem switch
    {
        null => string.Empty,
        GenerationActionProblem.Installed => _localizer[nameof(Strings.Gen_Result_Error_Installed)],
        GenerationActionProblem.NotFound => string.Empty,
        _ => _localizer.Format(nameof(Strings.Gen_Result_Error_Disk), result.Detail),
    };

    /// <summary>Opens the review when the job waits for it (a new one after the glossary was drafted again), closes it otherwise.</summary>
    private void SyncReview()
    {
        if (Job is not { Status: GenerationJobStatus.WaitingForReview } job)
        {
            if (Review is { } old)
            {
                old.StateChanged -= OnReviewStateChanged;
                Review = null;
            }

            return;
        }

        if (Review is { } current && current.Job.Id == job.Id && current.Job.Updated == job.Updated)
        {
            return;
        }

        if (Review is { } previous)
        {
            previous.StateChanged -= OnReviewStateChanged;
        }

        Review = new GlossaryReviewViewModel(job, _jobs, _localizer, _ui);
        Review.StateChanged += OnReviewStateChanged;
        _ = Review.LoadAsync();
    }

    private void OnReviewStateChanged(object? sender, EventArgs e) => RaiseControls();

    private void AskCancel()
    {
        if (Job is null)
        {
            return;
        }

        _dialogs.Show<GenerationCancelDialogViewModel>(new GenerationCancelRequest(Percent, OnCancelChosen));
    }

    /// <summary>Keep progress pauses a running job (a stopped one stays as it is); Delete the job's files cancels and deletes the folder.</summary>
    private void OnCancelChosen(GenerationCancelChoice choice)
    {
        switch (choice)
        {
            case GenerationCancelChoice.KeepProgress:
                if (IsRunning)
                {
                    _jobs.Pause(_game.Id);
                }

                _toasts.Show(new ToastViewModel(ToastTone.Info, _localizer[nameof(Strings.Gen_Toast_Kept)], []));
                break;
            case GenerationCancelChoice.DeleteJob:
                _ = DeleteJobAsync();
                break;
        }
    }

    private async Task DeleteJobAsync()
    {
        _acting = true;
        ActionError = string.Empty;
        RaiseControls();
        Pin(Job?.Id);
        var result = await _jobs.CancelAsync(_game.Id, deleteFolder: true);
        _ui.Post(() =>
        {
            _acting = false;
            ActionError = ActionProblem(result);
            if (result.Succeeded)
            {
                _toasts.Show(new ToastViewModel(ToastTone.Ok, _localizer[nameof(Strings.Gen_Toast_Deleted)], []));
            }

            Update(_game, _target, _update);
        });
    }

    private void ShowDetails()
    {
        if (Job is not { } job)
        {
            return;
        }

        var failure = job.Status == GenerationJobStatus.Failed ? job.Failure : null;
        _dialogs.Show<GenerationDetailsDialogViewModel>(new GenerationDetailsRequest(
            _game.Name,
            failure is null ? null : GenerationTexts.Failure(failure, AgentName, _localizer),
            failure?.Message,
            _details.Log.Select(LocalLine).ToList(),
            _jobs.FolderOf(_game.Id),
            failure is null ? null : () => _ = ResumeAsync()));
    }

    private string ActionProblem(GenerationActionResult result) => result.Problem switch
    {
        null => string.Empty,
        GenerationActionProblem.Busy => _localizer[nameof(Strings.Gen_ActionError_Busy)],
        GenerationActionProblem.Blocked => _localizer[nameof(Strings.Gen_ActionError_Blocked)],
        GenerationActionProblem.GameUnavailable => _localizer[nameof(Strings.Gen_ActionError_GameUnavailable)],
        GenerationActionProblem.NotFound => _localizer[nameof(Strings.Gen_ActionError_NotFound)],
        GenerationActionProblem.Disk => _localizer.Format(nameof(Strings.Gen_ActionError_Disk), result.Detail),
        _ => _localizer.Format(nameof(Strings.Gen_ActionError_Unexpected), result.Detail),
    };

    /// <summary>"Progress is saved: resume from stage Translate, chunk 312 of 800."</summary>
    private string ResumeFrom(GenerationJob job) => job.Stage == GenerationStage.Translate && job.Counters.Chunks > 0
        ? _localizer.Format(nameof(Strings.Gen_Banner_ResumeChunk), GenerationTexts.StepName(job.Stage, _localizer),
            Math.Min(job.Counters.ChunksDone + 1, job.Counters.Chunks), job.Counters.Chunks)
        : _localizer.Format(nameof(Strings.Gen_Banner_ResumeStage), GenerationTexts.StepName(job.Stage, _localizer));

    /// <summary>"2026-11-09T17:03:12Z Tool call: put_translations" → "18:03:12 Tool call: put_translations".</summary>
    private string LocalLine(string line)
    {
        var space = line.IndexOf(' ', StringComparison.Ordinal);
        if (space > 0 && DateTimeOffset.TryParse(line.AsSpan(0, space), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
        {
            return TimeZoneInfo.ConvertTime(at, _time.LocalTimeZone).ToString("T", _localizer.Culture) + line[space..];
        }

        return line;
    }

    /// <summary>
    /// Reads the job's details now and, while it runs, every <see cref="DetailsInterval"/>; one loop at a time, ended by
    /// <see cref="Close"/> or once the job stops (the next change starts it again).
    /// </summary>
    private void FollowDetails()
    {
        if (!_activated || Job is null || _closed.IsCancellationRequested || Interlocked.Exchange(ref _detailsLoop, 1) == 1)
        {
            return;
        }

        _ = DetailsLoopAsync();
    }

    private async Task DetailsLoopAsync()
    {
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                await RefreshDetailsAsync();
                if (!_jobs.IsRunning(_game.Id))
                {
                    break;
                }

                await Task.Delay(DetailsInterval, _time, _closed.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _detailsLoop, 0);
        }
    }

    /// <summary>The player chose an agent: it stays chosen whatever the agents' states do.</summary>
    private void Pick(GenerationAgentChoice card)
    {
        _agentPicked = true;
        Select(card);
    }

    private void Select(GenerationAgentChoice? card)
    {
        foreach (var agent in Agents)
        {
            agent.IsSelected = agent == card;
        }

        OnPropertyChanged(nameof(SelectedAgent));
        OnPropertyChanged(nameof(QualityModelLine));
        OnPropertyChanged(nameof(ShowWebLookup));
        SyncQualityOptions();
        RaiseStart();
    }

    private void PickQuality(GenerationQuality quality) => Quality = quality;

    /// <summary>The player picked a reader: the estimate reads the game that way again (the detected engine's = automatic).</summary>
    private void PickReader(string id)
    {
        if (!CanPickReader || id == Reader || ReaderOptions.FirstOrDefault(o => o.Id == id) is not { IsAvailable: true })
        {
            return;
        }

        _reader = id == DefaultReader ? null : id;
        SyncReaderOptions();
        Estimate();
    }

    private void SyncReaderOptions()
    {
        if (ReaderOptions is null)
        {
            return;
        }

        var reader = Reader;
        foreach (var option in ReaderOptions)
        {
            option.IsSelected = option.Id == reader;
            option.IsDetected = !option.IsAgent && option.Engine == _detected?.Engine;
            option.Name = GenerationReaderTexts.Name(option.Engine, _localizer);
            option.Blurb = GenerationReaderTexts.Blurb(option, _localizer);
        }

        OnPropertyChanged(nameof(ReaderName));
        OnPropertyChanged(nameof(ReaderBrandKey));
        OnPropertyChanged(nameof(HasReaderBrand));
        OnPropertyChanged(nameof(ReaderIcon));
        OnPropertyChanged(nameof(ShowReferencesPatchNote));
        OnPropertyChanged(nameof(CanPickReader));
    }

    partial void OnQualityChanged(GenerationQuality value)
    {
        SyncQualityOptions();
        Steps = BuildSteps();
        OnPropertyChanged(nameof(Steps));
        OnPropertyChanged(nameof(QualityName));
        OnPropertyChanged(nameof(QualityIcon));
        OnPropertyChanged(nameof(QualityModelLine));
        OnPropertyChanged(nameof(ShowWebLookup));
        OnPropertyChanged(nameof(TimeValue));
        OnPropertyChanged(nameof(LimitsValue));
    }

    /// <summary>The popover's rows for the selected agent and the estimate.</summary>
    private void SyncQualityOptions()
    {
        // Called from the constructor's agent selection before the rows exist.
        if (QualityOptions is null)
        {
            return;
        }

        foreach (var option in QualityOptions)
        {
            option.IsSelected = option.Quality == Quality;
            option.Name = GenerationQualityTexts.Name(option.Quality, _localizer);
            option.Blurb = GenerationQualityTexts.Blurb(option.Quality, _localizer);
            option.Model = GenerationQualityTexts.Model(option.Quality, SelectedAgent?.AgentId, _localizer);
            option.Time = _estimate?.Work.At(option.Quality) is { } w ? Approx + FormatTime(w.TimeLow, w.TimeHigh, _localizer) : string.Empty;
        }
    }

    private void CompareQualities() =>
        _dialogs.Show<GenerationQualityDialogViewModel>(new GenerationQualityCompareRequest(
            _game.Name,
            SelectedAgent?.AgentId,
            SelectedAgent?.Name ?? string.Empty,
            Quality,
            _estimate?.Work,
            w => Approx + FormatTime(w.TimeLow, w.TimeHigh, _localizer),
            w => _localizer.Format(nameof(Strings.Gen_Quality_Cell_Limits), Approx + FormatRange(w.LimitDaysLow, w.LimitDaysHigh, _localizer.Culture)),
            PickQuality));

    /// <summary>The default agent (Settings: the stored one while ready, else the first ready one), else the stored one, else the first.</summary>
    private void SelectDefaultAgent()
    {
        var stored = _settings.Current.DefaultAgent;
        var id = DefaultAgentRow.Resolve(stored, Agents.Where(a => a.IsReady).Select(a => a.AgentId))
            ?? Agents.FirstOrDefault(a => string.Equals(a.AgentId, stored, StringComparison.OrdinalIgnoreCase))?.AgentId
            ?? Agents.FirstOrDefault()?.AgentId;
        Select(Agents.FirstOrDefault(a => a.AgentId == id));
    }

    private void OnAgentStateChanged(object? sender, EventArgs e)
    {
        // Until the player picks one, the choice follows the default agent as the checks come in.
        if (!_agentPicked)
        {
            SelectDefaultAgent();
        }

        RaiseStart();
    }

    private void BuildLanguages()
    {
        var game = _packIndex.Current?.Index?.Find(_game.Id);
        _languages =
        [
            .. GameLanguages.Tags
                .Select(tag => new PackLanguageOption(tag, LanguageNames.Native(tag), game?.PacksIn(tag).Count ?? 0, tag == Language, SelectLanguage)
                {
                    EnglishName = EnglishName(tag),
                })
                .OrderBy(l => l.Name, LanguageNames.Order),
        ];
    }

    private void SelectLanguage(string tag)
    {
        if (!GameLanguages.IsKnown(tag) || tag == Language)
        {
            return;
        }

        Language = tag;
        LanguageQuery = string.Empty;
        BuildLanguages();
        OnPropertyChanged(nameof(Language));
        OnPropertyChanged(nameof(LanguageName));
        OnPropertyChanged(nameof(LanguageOptions));
        OnPropertyChanged(nameof(Checks));
        RefreshRequest();
        LoadReferences();
    }

    private IReadOnlyList<GenerationStepViewModel> BuildSteps()
    {
        var job = _current?.Job;
        var states = GenerationSteps.Of(job, Quality);
        return [.. GenerationSteps.For(job?.Options.Quality ?? Quality).Select((stage, i) => new GenerationStepViewModel(stage, GenerationTexts.StepName(stage, _localizer), states[i], i == states.Count - 1))];
    }

    /// <summary>"Unity (Mono) · supported by the toolkit", or why the toolkit can't read the game.</summary>
    private GenerationCheckViewModel EngineCheck()
    {
        if (_estimate is not { } e)
        {
            return new(IsEstimateFailed ? GenerationCheckState.Bad : GenerationCheckState.Pending, _localizer[nameof(Strings.Gen_Check_Engine_Pending)]);
        }

        var engine = e.Engine.Engine == GameEngine.Unknown ? _localizer[nameof(Strings.Game_Chip_EngineUnknown)] : e.Engine.DisplayName;
        return e.Source switch
        {
            TextSizeSource.Toolkit => new(GenerationCheckState.Ok, _localizer.Format(nameof(Strings.Gen_Check_Engine_Supported), engine)),
            TextSizeSource.UnknownEngine => new(GenerationCheckState.Warning, _localizer[nameof(Strings.Gen_Check_Engine_Unknown)]),
            TextSizeSource.EngineDisabled => new(GenerationCheckState.Warning, _localizer.Format(nameof(Strings.Gen_Check_Engine_Disabled), engine)),
            TextSizeSource.NoTool => new(GenerationCheckState.Warning, _localizer.Format(nameof(Strings.Gen_Check_Engine_NoTool), engine)),
            TextSizeSource.AgentChosen => new(GenerationCheckState.Warning, _localizer[nameof(Strings.Gen_Check_Engine_Agent)]),
            _ => new(GenerationCheckState.Warning, _localizer.Format(nameof(Strings.Gen_Check_Engine_Failed), engine, e.ToolkitError?.TrimEnd('.'))),
        };
    }

    /// <summary>"80 MB for the job's files · 120 GB free", or "Not enough space…".</summary>
    private GenerationCheckViewModel DiskCheck()
    {
        if (_estimate is not { } e)
        {
            return new(IsEstimateFailed ? GenerationCheckState.Bad : GenerationCheckState.Pending, _localizer[nameof(Strings.Gen_Check_Disk_Pending)]);
        }

        if (!e.Space.IsEnough)
        {
            return new(GenerationCheckState.Bad, _localizer.Format(
                nameof(Strings.Gen_Check_Disk_Short),
                AddGameText.FormatSize(_localizer, e.Space.NeededBytes),
                AddGameText.FormatSize(_localizer, e.Space.FreeBytes ?? 0)));
        }

        var text = _localizer.Format(nameof(Strings.Gen_Check_Disk_Job), AddGameText.FormatSize(_localizer, e.Space.NeededBytes));
        if (e.Space.FreeBytes is { } free)
        {
            text = _localizer.Format(nameof(Strings.Gen_Check_Disk_Free), text, AddGameText.FormatSize(_localizer, free));
        }

        return new(GenerationCheckState.Ok, text);
    }

    private GenerationCheckViewModel AgentCheck() => SelectedAgent switch
    {
        { IsReady: true } agent => new(GenerationCheckState.Ok, _localizer.Format(nameof(Strings.Gen_Check_Agent_Ready), agent.Name)),
        { IsStatusBusy: true } agent => new(GenerationCheckState.Pending, _localizer.Format(nameof(Strings.Gen_Check_Agent_Setup), agent.Name)),
        { } agent => new(GenerationCheckState.Bad, _localizer.Format(nameof(Strings.Gen_Check_Agent_Setup), agent.Name)),
        _ => new(GenerationCheckState.Bad, _localizer[nameof(Strings.Gen_Check_Agent_None)]),
    };

    private void RaiseStart()
    {
        OnPropertyChanged(nameof(Checks));
        OnPropertyChanged(nameof(StartBlock));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(StartBlockText));
        OnPropertyChanged(nameof(HasStartBlock));
        StartCommand.NotifyCanExecuteChanged();
    }

    private void RaiseAll()
    {
        if (_takeKey is not null && _takeKey != new RequestKey(_game.Id, Language))
        {
            RefreshRequest();
        }

        OnPropertyChanged(string.Empty);
        StartCommand.NotifyCanExecuteChanged();
        RetryEstimateCommand.NotifyCanExecuteChanged();
        RaiseControls();
    }

    private void RaiseControls()
    {
        OnPropertyChanged(nameof(CanResume));
        ContinueCommand.NotifyCanExecuteChanged();
        RegenerateCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        DetailsCommand.NotifyCanExecuteChanged();
    }

    private void RaiseDetails()
    {
        OnPropertyChanged(nameof(Recent));
        OnPropertyChanged(nameof(ShowRecent));
        OnPropertyChanged(nameof(BuildStepText));
        OnPropertyChanged(nameof(BuildFontNote));
        OnPropertyChanged(nameof(HasBuildFontNote));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(WarningCountText));
        OnPropertyChanged(nameof(Warnings));
        OnPropertyChanged(nameof(ShowWarnings));
        OnPropertyChanged(nameof(HasLimit));
        OnPropertyChanged(nameof(LimitValue));
        OnPropertyChanged(nameof(LimitPercent));
        OnPropertyChanged(nameof(LimitNote));
        OnPropertyChanged(nameof(LogText));
    }

    partial void OnIsWarningsOpenChanged(bool value) => OnPropertyChanged(nameof(ShowWarnings));

    private static string EnglishName(string tag)
    {
        try
        {
            return CultureInfo.GetCultureInfo(tag, predefinedOnly: true).EnglishName;
        }
        catch (CultureNotFoundException)
        {
            return tag;
        }
    }
}
