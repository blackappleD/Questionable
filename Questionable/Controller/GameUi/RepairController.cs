// Authored with LLM assistance, changes must be reviewed and owned by a human.
// Initial version reviewed and owned by @blackappleD
using Dalamud.Game.ClientState.Conditions;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using GrandCompany = FFXIVClientStructs.FFXIV.Client.UI.Agent.GrandCompany;
using ObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;
namespace Questionable.Controller.GameUi;

/// <summary>
///     Drives the Repair window (opened by the Repair general action, or by talking to a mender) from the
///     framework update. The quest task loop pauses while the character is occupied by NPC talk or the repair
///     animation, so the clicks can't live in a task executor.
/// </summary>
[RegisterSingleton]
internal sealed unsafe class RepairController : IDisposable
{
    private const uint RepairGeneralActionId = 6;
    // Condition counts 300 per percent, so an intact item reads 30000.
    private const float ConditionPerPercent = 300f;
    private const uint MaxConditionRaw = 30_000;
    // The first 13 equipped slots hold gear; the last is the soul crystal, which never wears.
    private const int EquippedGearSlotCount = 13;
    // Gear only counts as repaired when it ends this far above the threshold.
    private const float SuccessMarginPercent = 5f;
    // Above this with the confirmation gone, the repair has landed even if its animation flag was missed.
    private const float RepairDoneConditionPercent = 95f;

    private const string RepairAddonName = "Repair";
    private const string SelectYesnoAddonName = "SelectYesno";
    private const string SelectIconStringAddonName = "SelectIconString";
    private const string SelectStringAddonName = "SelectString";
    private const string TalkAddonName = "Talk";
    // Menders that aren't Grand Company menders open a talk menu first; only these words mark its repair entry.
    private static readonly string[] RepairMenuKeywords = ["repair", "修理", "reparatur", "répar"];

    private static readonly TimeSpan ClickInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan OpenWindowTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(10);

    private const uint MaelstromMenderTerritoryId = 128;
    private const uint MaelstromMenderDataId = 1003251;
    private const uint TwinAdderMenderTerritoryId = 132;
    private const uint TwinAdderMenderDataId = 1000394;
    private const uint ImmortalFlamesMenderTerritoryId = 130;
    private const uint ImmortalFlamesMenderDataId = 1004416;
    private static readonly Vector3 MaelstromMenderPosition = new(17.715698f, 40.200005f, 3.9520264f);
    private static readonly Vector3 TwinAdderMenderPosition = new(24.826416f, -8f, 93.18677f);
    private static readonly Vector3 ImmortalFlamesMenderPosition = new(32.85266f, 6.999999f, -81.31531f);

    private readonly IFramework _framework;
    private readonly ICondition _condition;
    private readonly IClientState _clientState;
    private readonly IDataManager _dataManager;
    private readonly Configuration _configuration;
    private readonly ILogger<RepairController> _logger;

    private EState _state = EState.Idle;
    private DateTime _deadline;
    private DateTime _nextClickAt;
    private bool _sawAnimation;
    private bool _npcRepair;

    internal sealed record Mender(uint TerritoryId, Vector3 Position, uint DataId, string Name);

    public RepairController(IFramework framework, ICondition condition, IClientState clientState, IDataManager dataManager,
        Configuration configuration, ILogger<RepairController> logger)
    {
        _framework = framework;
        _condition = condition;
        _clientState = clientState;
        _dataManager = dataManager;
        _configuration = configuration;
        _logger = logger;

        _framework.Update += FrameworkUpdate;
    }

    private enum EState
    {
        Idle,
        OpeningWindow,
        ClickingRepairAll,
        WaitingForRepair,
        // A mender keeps the character in its event until the Repair window and its talk menu are closed.
        ClosingWindows,
    }

    public bool IsBusy => _state != EState.Idle;

    /// <summary>Set once a repair attempt ends: whether the gear ended above the configured threshold.</summary>
    public bool LastRepairSucceeded { get; private set; }

    public void Dispose() => _framework.Update -= FrameworkUpdate;

    public static float LowestEquippedConditionPercent()
    {
        InventoryContainer* container = EquippedItems();
        if (container == null)
            return 100f;

        uint lowest = MaxConditionRaw;
        bool anyWorn = false;
        for (int slotIndex = 0; slotIndex < EquippedGearSlotCount; slotIndex++)
        {
            InventoryItem* slot = container->GetInventorySlot(slotIndex);
            if (slot == null || slot->ItemId == 0)
                continue;

            anyWorn = true;
            if (slot->Condition < lowest)
                lowest = slot->Condition;
        }

        return anyWorn ? lowest / ConditionPerPercent : 100f;
    }

    public bool NeedsRepair() => LowestEquippedConditionPercent() <= _configuration.General.AutoRepairThresholdPercent;

    private bool RepairedAboveThreshold() =>
        LowestEquippedConditionPercent() > _configuration.General.AutoRepairThresholdPercent + SuccessMarginPercent;

    // Every worn piece names the Dark Matter grade it needs; any higher grade repairs it too.
    public bool HasDarkMatterForAllEquipped()
    {
        InventoryManager* inventory = InventoryManager.Instance();
        InventoryContainer* container = EquippedItems();
        if (inventory == null || container == null)
            return false;

        var items = _dataManager.GetExcelSheet<Item>();
        var grades = _dataManager.GetExcelSheet<ItemRepairResource>();
        for (int slotIndex = 0; slotIndex < EquippedGearSlotCount; slotIndex++)
        {
            InventoryItem* slot = container->GetInventorySlot(slotIndex);
            if (slot == null || slot->ItemId == 0 || !items.TryGetRow(slot->ItemId, out Item item))
                continue;

            uint required = item.ItemRepair.ValueNullable?.Item.RowId ?? 0;
            if (required != 0 && !grades.Any(x => x.Item.RowId >= required && inventory->GetInventoryItemCount(x.Item.RowId) > 0))
                return false;
        }

        return true;
    }

    public Mender? ResolveMender()
    {
        if (_configuration.General.PreferredRepairNpc is { } custom)
            return new Mender(custom.TerritoryId, new Vector3(custom.X, custom.Y, custom.Z), custom.DataId, custom.Name);

        PlayerState* playerState = PlayerState.Instance();
        if (playerState == null)
            return null;

        return (GrandCompany)playerState->GrandCompany switch
        {
            GrandCompany.Maelstrom => GrandCompanyMender(MaelstromMenderTerritoryId, MaelstromMenderPosition, MaelstromMenderDataId),
            GrandCompany.TwinAdder => GrandCompanyMender(TwinAdderMenderTerritoryId, TwinAdderMenderPosition, TwinAdderMenderDataId),
            GrandCompany.ImmortalFlames => GrandCompanyMender(ImmortalFlamesMenderTerritoryId, ImmortalFlamesMenderPosition, ImmortalFlamesMenderDataId),
            _ => null,
        };
    }

    /// <summary>Null unless the current target is an event NPC, the only kind that can run a repair.</summary>
    public Configuration.RepairNpc? CaptureTargetAsRepairNpc()
    {
        TargetSystem* targetSystem = TargetSystem.Instance();
        var target = targetSystem == null ? null : targetSystem->Target;
        if (target == null || target->ObjectKind != ObjectKind.EventNpc)
            return null;

        uint dataId = target->BaseId;
        string name = NpcName(dataId);
        if (string.IsNullOrEmpty(name))
            name = target->NameString;

        Vector3 position = target->Position;
        return new Configuration.RepairNpc
        {
            TerritoryId = _clientState.TerritoryType,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            DataId = dataId,
            Name = name,
        };
    }

    public void BeginSelfRepair()
    {
        _logger.LogInformation("Self-repair: using the Repair action, lowest condition {Condition:F1}%", LowestEquippedConditionPercent());
        if (!TriggerRepairAction())
        {
            _logger.LogWarning("Self-repair: the Repair action could not be used");
            LastRepairSucceeded = false;
            return;
        }

        _npcRepair = false;
        Enter(EState.OpeningWindow, OpenWindowTimeout);
    }

    /// <summary>Call right after interacting with the mender.</summary>
    public void BeginNpcRepair()
    {
        _logger.LogInformation("NPC repair: waiting for the mender's menu or Repair window, lowest condition {Condition:F1}%",
            LowestEquippedConditionPercent());
        _npcRepair = true;
        Enter(EState.OpeningWindow, OpenWindowTimeout);
    }

    public void Cancel()
    {
        if (_state == EState.Idle)
            return;

        _logger.LogInformation("Repair cancelled in state {State}", _state);
        Finish();
    }

    private void FrameworkUpdate(IFramework framework)
    {
        if (_state == EState.Idle)
            return;

        try
        {
            Tick();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Repair failed in state {State}", _state);
            if (_state == EState.ClosingWindows)
                _state = EState.Idle;
            else
                Finish();
        }
    }

    private void Tick()
    {
        DateTime now = DateTime.Now;
        switch (_state)
        {
            case EState.OpeningWindow:
                if (AddonReady(RepairAddonName, out _))
                {
                    Enter(EState.ClickingRepairAll, ConfirmTimeout);
                    return;
                }

                if (now > _deadline)
                {
                    _logger.LogWarning("Repair: the Repair window never opened");
                    Finish();
                    return;
                }

                if (now >= _nextClickAt)
                    AdvanceMenderTalk();
                return;

            case EState.ClickingRepairAll:
                if (AddonReady(SelectYesnoAddonName, out AtkUnitBase* yesno))
                {
                    new AddonMaster.SelectYesno(yesno).Yes();
                    _sawAnimation = false;
                    Enter(EState.WaitingForRepair, FinishTimeout);
                    return;
                }

                // A disabled Repair All (nothing to pay with, nothing worn) never raises the confirmation.
                if (now > _deadline || !AddonReady(RepairAddonName, out AtkUnitBase* repair))
                {
                    _logger.LogWarning("Repair: no confirmation appeared, Repair All is likely disabled");
                    Finish();
                    return;
                }

                if (now >= _nextClickAt)
                {
                    new AddonMaster.Repair(repair).RepairAll();
                    _nextClickAt = now + ClickInterval;
                }

                return;

            case EState.WaitingForRepair:
                // The condition jumps to full once the repair lands. Self-repair also raises Occupied39 for its
                // animation, but a mender keeps that flag up for the whole talk, so it can't be the only signal.
                bool occupied = _condition[ConditionFlag.Occupied39];
                if (occupied)
                    _sawAnimation = true;

                if (now > _deadline ||
                    (!AddonReady(SelectYesnoAddonName, out _) && LowestEquippedConditionPercent() > RepairDoneConditionPercent) ||
                    (!_npcRepair && _sawAnimation && !occupied))
                    Finish();
                return;

            case EState.ClosingWindows:
                if (now > _deadline)
                {
                    _logger.LogWarning("Repair: could not close the repair windows");
                    _state = EState.Idle;
                }
                else if (now >= _nextClickAt && !CloseNextWindow())
                    _state = EState.Idle;
                return;
        }
    }

    /// <summary>False once nothing is left to close.</summary>
    private bool CloseNextWindow()
    {
        _nextClickAt = DateTime.Now + ClickInterval;
        if (GenericHelpers.TryGetAddonByName(RepairAddonName, out AtkUnitBase* repair) && repair->IsVisible)
        {
            _logger.LogDebug("Repair: closing the Repair window");
            repair->Close(true);
            return true;
        }

        if (!_npcRepair)
            return false;

        if (AddonReady(SelectIconStringAddonName, out AtkUnitBase* iconString))
        {
            _logger.LogDebug("Repair: closing the mender's talk menu");
            iconString->Close(true);
            return true;
        }

        if (AddonReady(SelectStringAddonName, out AtkUnitBase* selectString))
        {
            _logger.LogDebug("Repair: closing the mender's talk menu");
            selectString->Close(true);
            return true;
        }

        if (AddonReady(TalkAddonName, out AtkUnitBase* talk))
        {
            new AddonMaster.Talk(talk).Click();
            return true;
        }

        // The event can linger a moment after the last window closes.
        return _condition[ConditionFlag.OccupiedInEvent];
    }

    // Grand Company menders open the Repair window straight away; other repair NPCs first talk or offer a menu.
    private void AdvanceMenderTalk()
    {
        if (AddonReady(SelectIconStringAddonName, out AtkUnitBase* iconString))
        {
            var entries = new AddonMaster.SelectIconString(iconString).Entries;
            int index = Array.FindIndex(entries, x => IsRepairEntry(x.Text));
            _logger.LogInformation("Repair: picking talk menu entry {Index}", index < 0 ? 0 : index);
            if (entries.Length > 0)
                entries[Math.Max(index, 0)].Select();
            _nextClickAt = DateTime.Now + ClickInterval;
        }
        else if (AddonReady(SelectStringAddonName, out AtkUnitBase* selectString))
        {
            var entries = new AddonMaster.SelectString(selectString).Entries;
            int index = Array.FindIndex(entries, x => IsRepairEntry(x.Text));
            _logger.LogInformation("Repair: picking talk menu entry {Index}", index < 0 ? 0 : index);
            if (entries.Length > 0)
                entries[Math.Max(index, 0)].Select();
            _nextClickAt = DateTime.Now + ClickInterval;
        }
        else if (AddonReady(TalkAddonName, out AtkUnitBase* talk))
        {
            new AddonMaster.Talk(talk).Click();
            _nextClickAt = DateTime.Now + ClickInterval;
        }
    }

    private static bool IsRepairEntry(string? text) =>
        !string.IsNullOrEmpty(text) && RepairMenuKeywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase));

    private void Enter(EState state, TimeSpan timeout)
    {
        _state = state;
        _deadline = DateTime.Now + timeout;
        _nextClickAt = DateTime.Now + ClickInterval;
    }

    private void Finish()
    {
        AgentInterface* repairAgent = AgentModule.Instance()->GetAgentByInternalId(AgentId.Repair);
        if (repairAgent != null)
            repairAgent->Hide();
        Enter(EState.ClosingWindows, CloseTimeout);
        _nextClickAt = DateTime.Now;
        LastRepairSucceeded = RepairedAboveThreshold();
        _logger.LogInformation("Repair finished, lowest condition {Condition:F1}%, succeeded: {Succeeded}",
            LowestEquippedConditionPercent(), LastRepairSucceeded);
    }

    private static bool TriggerRepairAction()
    {
        ActionManager* actionManager = ActionManager.Instance();
        return actionManager != null && actionManager->UseAction(ActionType.GeneralAction, RepairGeneralActionId);
    }

    private Mender GrandCompanyMender(uint territoryId, Vector3 position, uint dataId)
    {
        string name = NpcName(dataId);
        return new Mender(territoryId, position, dataId, string.IsNullOrEmpty(name) ? "Mender" : name);
    }

    private string NpcName(uint dataId) =>
        _dataManager.GetExcelSheet<ENpcResident>().GetRowOrDefault(dataId)?.Singular.ExtractText() ?? string.Empty;

    private static InventoryContainer* EquippedItems()
    {
        InventoryManager* inventory = InventoryManager.Instance();
        if (inventory == null)
            return null;

        InventoryContainer* container = inventory->GetInventoryContainer(InventoryType.EquippedItems);
        return container != null && container->IsLoaded ? container : null;
    }

    private static bool AddonReady(string addonName, out AtkUnitBase* addon) =>
        GenericHelpers.TryGetAddonByName(addonName, out addon) && GenericHelpers.IsAddonReady(addon);
}
