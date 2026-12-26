using Dalamud.Game.Gui.Toast;
using Dalamud.Game.Text.SeStringHandling;
using I18N.DotNet;
using Lumina.Excel.Sheets;
namespace Questionable;

[RegisterSingleton]
internal sealed class DalamudInitializer : IDisposable
{
    private readonly Configuration _configuration;
    private readonly ConfigWindow _configWindow;
    private readonly IFramework _framework;
    private readonly HighlightObject _highlightObject;
    private readonly ILogger<DalamudInitializer> _logger;
    private readonly MovementController _movementController;
    private readonly OneTimeSetupWindow _oneTimeSetupWindow;
    private readonly PartyWatchDog _partyWatchDog;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly QuestController _questController;
    private readonly QuestWindow _questWindow;
    private readonly IChatGui _chatGui;
    private readonly IClientState _clientState;
    private readonly IToastGui _toastGui;
    private readonly WindowSystem _windowSystem;
    private bool _disposed;
    internal bool FlagGearUnequippable;
    internal bool FlagUnableExecuteCommand;

    public DalamudInitializer(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        QuestController questController,
        MovementController movementController,
        WindowSystem windowSystem,
        OneTimeSetupWindow oneTimeSetupWindow,
        QuestWindow questWindow,
        DebugOverlay debugOverlay,
        ConfigWindow configWindow,
        QuestSelectionWindow questSelectionWindow,
        QuestValidationWindow questValidationWindow,
        JournalProgressWindow journalProgressWindow,
        PriorityWindow priorityWindow,
        PathEditorWindow pathEditorWindow,
        IChatGui chatGui,
        IClientState clientState,
        IToastGui toastGui,
        Configuration configuration,
        HighlightObject highlightObject,
        PartyWatchDog partyWatchDog,
        ILogger<DalamudInitializer> logger)
    {
        _pluginInterface = pluginInterface;
        _framework = framework;
        _questController = questController;
        _movementController = movementController;
        _windowSystem = windowSystem;
        _oneTimeSetupWindow = oneTimeSetupWindow;
        _questWindow = questWindow;
        _configWindow = configWindow;
        _chatGui = chatGui;
        _clientState = clientState;
        _toastGui = toastGui;
        _configuration = configuration;
        _highlightObject = highlightObject;
        _partyWatchDog = partyWatchDog;
        _logger = logger;
        SetupI18N(_configuration.General.Language);

        oneTimeSetupWindow.WindowName = _L("Questionable Setup") + "###QuestionableOneTimeSetup";
        debugOverlay.WindowName = _L("Questionable Debug Overlay") + "###QuestionableDebugOverlay";
        questSelectionWindow.WindowName = _L("Quest Selection") + "{WindowId}";
        questValidationWindow.WindowName = _L("Quest Validation") + "###QuestionableValidator";
        journalProgressWindow.WindowName = _L("Journal Progress") + "###QuestionableJournalProgress";
        priorityWindow.WindowName = _L("Priority Quests") + "###QuestionableQuestPriority";
        pathEditorWindow.WindowName = _L("Path Editor") + "###QuestionablePathEditor";
        configWindow.WindowName = _L("Config - Questionable") + "###QuestionableConfig";

        _windowSystem.AddWindow(oneTimeSetupWindow);
        _windowSystem.AddWindow(questWindow);
        _windowSystem.AddWindow(configWindow);
        _windowSystem.AddWindow(debugOverlay);
        _windowSystem.AddWindow(questSelectionWindow);
        _windowSystem.AddWindow(questValidationWindow);
        _windowSystem.AddWindow(journalProgressWindow);
        _windowSystem.AddWindow(priorityWindow);
        _windowSystem.AddWindow(pathEditorWindow);

        _pluginInterface.UiBuilder.Draw += _windowSystem.Draw;
        _pluginInterface.UiBuilder.OpenMainUi += ToggleQuestWindow;
        _pluginInterface.UiBuilder.OpenConfigUi += _configWindow.Toggle;
        _framework.Update += FrameworkUpdate;
        _clientState.Login += OnLogin;
        _toastGui.Toast += OnToast;
        _toastGui.ErrorToast += OnErrorToast;
        _toastGui.QuestToast += OnQuestToast;
        _configuration.Advanced.AbandonQuestBeforeCompletion = false;
        _configuration.Advanced.RemoveFromPriorityWhenAbandoned = false;
        if (_configuration.Advanced.StartMinimized)
            _questWindow.IsMinimized = true;

        if (_configuration.Advanced.ShowWindowOnStart)
            ToggleQuestWindow();
    }

    public void Dispose()
    {
        // Idempotent: QuestionablePlugin.DisposeAsync calls this up-front to unhook Dalamud event
        // sources before the DI container is disposed, and MS.DI then calls it again during the
        // container's own disposal walk. Second call must be a no-op.
        if (_disposed)
            return;
        _disposed = true;

        _toastGui.QuestToast -= OnQuestToast;
        _toastGui.ErrorToast -= OnErrorToast;
        _toastGui.Toast -= OnToast;
        _clientState.Login -= OnLogin;
        _framework.Update -= FrameworkUpdate;
        _pluginInterface.UiBuilder.OpenConfigUi -= _configWindow.Toggle;
        _pluginInterface.UiBuilder.OpenMainUi -= ToggleQuestWindow;
        _pluginInterface.UiBuilder.Draw -= _windowSystem.Draw;

        _windowSystem.RemoveAllWindows();
    }

    private void FrameworkUpdate(IFramework framework)
    {
        _partyWatchDog.Update();
        _questController.Update();

        try
        {
            _movementController.Update();
        }
        catch (MovementController.PathfindingFailedException e)
        {
            _logger.LogError(e, $"PathfindingFailedException NeverFly:{_configuration.Advanced.NeverFly}");
            string navmeshPluginName = _movementController.NavmeshPluginName;
            if (_configuration.Advanced.NeverFly)
                _chatGui.PrintError(_LF("{0} was not able to find a path. This may be due to the " +
                    "'Disable flying' setting in QST config > Advanced. Please uncheck this if you expected this " +
                    "to run fine.", navmeshPluginName) + $" {e.Message}",
                    CommandHandler.MessageTag, CommandHandler.TagColor);
            else
                _chatGui.PrintError(_LF("{0} was not able to find a path! Please report this to " +
                    "Questionable developers.", navmeshPluginName) +
                    $" {_questController.CurrentQuest?.ToString() ?? ""} {e.Message}",
                    CommandHandler.MessageTag, CommandHandler.TagColor);
            _questController.Stop(_L("Pathfinding failed"));
        }
    }

    private void OnToast(ref SeString message, ref ToastOptions options, ref bool isHandled) => _logger.LogTrace("Normal Toast: {Message}", message);

    private void OnErrorToast(ref SeString message, ref bool isHandled)
    {
        if (DialogueReferenceResolver.IsMatch(
                message.ToString(),
                new(Svc.Data.GetExcelSheet<LogMessage>().GetRow(1951).Text.ToRegex())) // 'contains gear unequippable'
            && _questController.IsRunning)
        {
            FlagGearUnequippable = true;
            _logger.LogDebug("Toast: Gear Unequippable");
        }
        else if (FlagGearUnequippable)
        {
            FlagGearUnequippable = false;
        }

        if (DialogueReferenceResolver.IsMatch(
                message.ToString(),
                new(Svc.Data.GetExcelSheet<LogMessage>().GetRow(7777).Text.ToRegex())) // 'unable to execute command while in flight'
            && _questController.IsRunning)
        {
            FlagUnableExecuteCommand = true;
            _logger.LogDebug("Toast: UnableExecuteCommand");
        }
        else if (FlagUnableExecuteCommand)
        {
            FlagUnableExecuteCommand = false;
        }

        _logger.LogTrace("Error Toast: {Message}", message);
    }

    private void OnQuestToast(ref SeString message, ref QuestToastOptions options, ref bool isHandled) => _logger.LogTrace("Quest Toast: {Message}", message);

    private void OnLogin()
    {
        if (_configuration.General.OpenWindowOnLogin && _configuration.IsPluginSetupComplete())
            _questWindow.IsOpenAndUncollapsed = true;
    }

    private void ToggleQuestWindow()
    {
        if (_configuration.IsPluginSetupComplete())
        {
            _questWindow.ToggleOrUncollapse();
        }
        else
        {
            _oneTimeSetupWindow.IsOpenAndUncollapsed = true;
        }
    }

    internal static void SetupI18N(CultureInfo culture) => GlobalLocalizer.Localizer.Load(culture);
    internal static void SetupI18N(string language)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        GlobalLocalizer.Localizer.LoadXML(
            Path.Combine(Svc.PluginInterface.AssemblyLocation.Directory?.FullName ??
                new FileInfo(typeof(DalamudInitializer).Assembly.Location).DirectoryName ?? "", "Resources", "I18N.xml"),
            CultureInfo.CurrentUICulture);
    }
}
