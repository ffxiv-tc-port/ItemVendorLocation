using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using CheapLoc;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using ItemVendorLocation.Models;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using ItemVendorLocation.IPC;
using System.Threading.Tasks;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Game.Text;
using ItemInfo = ItemVendorLocation.Models.ItemInfo;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;

namespace ItemVendorLocation;

public class EntryPoint : IDalamudPlugin
{
    private readonly string _buttonName;

    public ItemLookup ItemLookup;
    public static string Name => "ItemVendorLocation";

    public const string _commandName = "/pvendor";

    private readonly WindowSystem _windowSystem;
    private readonly ExcelSheet<Item> _items;

    // ItemDetail 字串陣列裡「商店販售價格」那一行的索引。
    private const int ShopSellingPriceStringIndex = 63;

    // TODO: I'm keeping track of this in too many locations. It needs to be cleaned up.
    private static uint _currentItemId = 0;

    // 目前的 NPC 描邊／商店染色是不是結果視窗設的：是＝關掉結果視窗就清；
    // 聊天欄單筆結果（/pvendor 等）設的不隨關窗清，照舊等買到那件道具或被下一次查詢取代。換區域不清。
    internal static volatile bool HighlightOwnedByResultsWindow;

    public EntryPoint(IDalamudPluginInterface pi)
    {
        _ = pi.Create<Service>();

        Localization.SetupLocalization(Service.ClientState.ClientLanguage);
        _buttonName = Loc.Localize("ContextMenuItem", "Vendor location");
        ItemLookup = new();
        Service.Plugin = this;
        Service.Configuration = pi.GetPluginConfig() as PluginConfiguration ?? new PluginConfiguration();
        Service.LifestreamIpc = new();

        Service.HighlightObject = new();
        Service.HighlightMenus = new();

        // Initialize the UI
        _windowSystem = new(typeof(EntryPoint).AssemblyQualifiedName);
        Service.SettingsUi = new();
        Service.VendorResultsUi = new();

        _items = Service.DataManager.GetExcelSheet<Item>()!;

        _windowSystem.AddWindow(Service.VendorResultsUi);
        _windowSystem.AddWindow(Service.SettingsUi);

        Service.ContextMenu.OnMenuOpened += ContextMenu_OnMenuOpened;
        Service.Interface.UiBuilder.Draw += _windowSystem.Draw;
        Service.Interface.UiBuilder.OpenConfigUi += OnOpenConfigUi;
        Service.GameInventory.InventoryChangedRaw += OnInventoryChanged;

        Service.AddonLifecycle.RegisterListener(AddonEvent.PreDraw, "MiragePrismPrismItemDetail", OnMiragePrismPrismItemDetailPreDraw);
        Service.AddonLifecycle.RegisterListener(AddonEvent.PreRequestedUpdate, "ItemDetail", OnItemDetailPreRequestedUpdate);

        _ = Service.CommandManager.AddHandler(_commandName, new(OnCommand)
        {
            HelpMessage = Loc.Localize("CommandHelpMessage", "Displays the Item Vendor Location config window"),

        });

        // 對外的 IPC（ChatTwo 訂閱與自己的 4 個端點）放最後：別的插件不會在上面任何一步還沒做完時就呼叫進來。
        Service.ChatTwoIpc = new(pi);
        Service.ChatTwoIpc.OnOpenChatTwoItemContextMenu += OnOpenChatTwoItemContextMenu;
        Service.ChatTwoIpc.Enable();
        Service.ItemVendorLocationIpc = new();
    }

    private void OnInventoryChanged(IReadOnlyCollection<InventoryEventArgs> events)
    {
        foreach (var e in events)
        {
            if ((e.Type == GameInventoryEvent.Changed || e.Type == GameInventoryEvent.Added) && e.Item.ItemId == _currentItemId)
            {
                HighlightOwnedByResultsWindow = false;
                Service.HighlightObject.ClearNpcInfo();
                Service.HighlightMenus.ClearAllInfo();
            }
        }
    }

    /// <summary>結果視窗關閉時呼叫（框架執行緒）：描邊是視窗設的才清。</summary>
    internal static void OnResultsWindowClosed()
    {
        if (!HighlightOwnedByResultsWindow)
        {
            return;
        }

        HighlightOwnedByResultsWindow = false;
        _currentItemId = 0;
        Service.HighlightObject.ClearNpcInfo();
        Service.HighlightMenus.ClearAllInfo();
    }

    private static unsafe void OnMiragePrismPrismItemDetailPreDraw(AddonEvent type, AddonArgs args)
    {
        var addon = (AtkUnitBase*)args.Addon.Address;
        var componentNode = addon->GetComponentByNodeId(16);
        if (componentNode == null)
        {
            return;
        }

        // 🔴 `GetTextNodeById` 與 `GetAsAtkTextNode` 都是 [MemberFunction] 原生呼叫，不是受管理
        // 轉型：id 2 的文字節點不存在時 GetTextNodeById 回 null，把 null 當 this 交進
        // GetAsAtkTextNode 就是 AccessViolationException。這裡是每影格 PreDraw 路徑，
        // 取不到節點就直接跳過這一幀（不寫 log —— 每幀路徑寫 log 會把整份 log 洗掉）。
        var rawTextNode = componentNode->GetTextNodeById(2);
        if (rawTextNode == null)
        {
            return;
        }

        // GetAsAtkTextNode() 同時是節點型別的檢查：型別不是 Text 時回 null。
        var textNode = rawTextNode->GetAsAtkTextNode();
        if (textNode == null)
        {
            return;
        }

        // 這個判斷是「本外掛已經附加過了嗎」的等冪守衛,不是在比對遊戲的文字——
        // 附加內容由 Utilities.GetToolTipString 產生,開頭固定是 ShopSellingPriceLabel。
        // 標籤在地化之後,守衛也必須換成同一個字串,否則每影格都會再附加一次。
        // 直接比原始位元組：純文字在 SeString 裡就是原樣的 UTF-8，不必每幀解析 payload。
        _shopSellingPriceLabelUtf8 ??= Encoding.UTF8.GetBytes(Utilities.ShopSellingPriceLabel);
        if (textNode->NodeText.AsSpan().IndexOf(_shopSellingPriceLabelUtf8) >= 0)
        {
            return;
        }

        // 🔴 每影格 PreDraw 路徑。`Service.GameGui.GetUIModule()` 的 `.Address` 合法為 0（Framework 尚未建立時），
        // 把 0 轉型成 UIModule* 再解參考就是 try/catch 攔不到的 AccessViolationException。
        // 中間每一跳都是獨立的 null 路徑；取不到就安靜跳過這一幀，不寫 log。
        var uiModuleAddress = Service.GameGui.GetUIModule().Address;
        if (uiModuleAddress == nint.Zero)
        {
            return;
        }

        var agents = ((UIModule*)uiModuleAddress)->GetAgentModule();
        if (agents == null)
        {
            return;
        }

        var agent = (AgentMiragePrismPrismItemDetail*)agents->GetAgentByInternalId(AgentId.MiragePrismPrismItemDetail);
        if (agent == null)
        {
            return;
        }

        var itemId = Utilities.CorrectItemId(agent->ItemId);
        var suffix = new SeStringBuilder().AddText("    ").Append(Utilities.GetToolTipString(itemId)).BuiltString.Encode();
        // 原文位元組原樣接上附加段：原文可能帶 payload，轉成 C# 字串再寫回會把它們變成 U+FFFD。
        var original = textNode->NodeText.AsSpan();
        var combined = new byte[original.Length + suffix.Length + 1];
        original.CopyTo(combined);
        suffix.CopyTo(combined.AsSpan(original.Length));
        textNode->SetText((ReadOnlySpan<byte>)combined);
    }

    private static byte[]? _shopSellingPriceLabelUtf8;

    private void ContextMenu_OnMenuOpened(IMenuOpenedArgs args)
    {
        var itemInfos = Utilities.GetItemInfoFromContextMenu(args);
        if (itemInfos.Count == 0)
        {
            return;
        }

        foreach (var (itemInfo, isGlamour) in itemInfos)
        {
            var menuItem = new MenuItem
            {
                IsEnabled = true,
                IsReturn = false,
                IsSubmenu = false,
                Prefix = SeIconChar.BoxedLetterV,
                PrefixColor = 518,
            };

            if (isGlamour)
                menuItem.Name = _buttonName + Loc.Localize("GlamourSuffix", "(Glamour)");
            else
                menuItem.Name = _buttonName;

            menuItem.OnClicked = _ => { ContextMenuCallback(itemInfo); };
            args.AddMenuItem(menuItem);
        }
    }

    private void OnCommand(string command, string args)
    {
        if (args.IsNullOrEmpty())
        {
            Service.SettingsUi.IsOpen = true;
            return;
        }

        if (args == "config")
        {
            Service.SettingsUi.IsOpen = true;
            return;
        }

        // 背景執行緒：沒人 await 這個 Task，例外只會在 GC 終結時記一行沒有插件名的 log ⇒ 在這裡接住並告訴使用者。
        _ = Task.Run(() =>
        {
            try
            {
                SearchVendors(args);
            }
            catch (Exception ex)
            {
                Service.PluginLog.Error(ex, $"/pvendor 搜尋「{args}」失敗");
                Utilities.OutputChatLine(Loc.Localize("SearchFailed", "Vendor search failed, see /xllog for details."));
            }
        });
    }

    private void SearchVendors(string args)
    {
        // 使用者照遊戲畫面打的名字可能是 Singular（台服有 20 列與 Name 不同），兩欄都認。
        var wanted = ItemNameMatch.Normalize(args);
        bool IsExactName(Item i) => string.Equals(ItemNameMatch.Normalize(i.Name.ExtractText()), wanted, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(ItemNameMatch.Normalize(i.Singular.ExtractText()), wanted, StringComparison.OrdinalIgnoreCase);
        var exact = wanted.Length == 0 ? [] : _items.Where(IsExactName).ToList();
        if (exact.Count > 0)
        {
            foreach (var itemDetails in exact.Select(item => ItemLookup.GetItemInfo(item.RowId)).Where(itemDetails => itemDetails != null))
            {
                ShowSingleVendor(itemDetails!);
            }

            return;
        }

        var items = _items.Where(i => i.Name.ExtractText().Contains(args, StringComparison.OrdinalIgnoreCase)
                                      || i.Singular.ExtractText().Contains(args, StringComparison.OrdinalIgnoreCase)).ToList();
        switch (items.Count)
        {
            case 0:
                Utilities.OutputChatLine(string.Format(Loc.Localize("NoItemsFound", " No items found for \"{0}\""), args));
                return;
            case > 20:
                Utilities.OutputChatLine(Loc.Localize("RefineSearch", "You may want to refine your search"));
                break;
        }

        uint results = 0;
        foreach (var item in items)
        {
            if (results == Service.Configuration.MaxSearchResults)
            {
                Utilities.OutputChatLine(string.Format(Loc.Localize("DisplayedMatches", "Displayed {0}/{1} matches."), Service.Configuration.MaxSearchResults, items.Count));
                if (items.Count > Service.Configuration.MaxSearchResults)
                {
                    Utilities.OutputChatLine(Loc.Localize("BeMoreSpecific", "You may want to be more specific."));
                }

                break;
            }

            var itemDetails = ItemLookup.GetItemInfo(item.RowId);
            if (itemDetails == null)
            {
                continue;
            }

            results++;
            ShowSingleVendor(itemDetails);
        }

        if (results == 0)
        {
            Utilities.OutputChatLine(string.Format(Loc.Localize("NoVendorsFound", "No vendors found for \"{0}\""), args));
        }
    }

    private void OnOpenConfigUi()
    {
        Service.SettingsUi.IsOpen = true;
    }

    private void OnOpenChatTwoItemContextMenu(uint itemId)
    {
        var itemInfo = ItemLookup.GetItemInfo(itemId);
        if (itemInfo == null)
        {
            return;
        }

        if (ImGui.Selectable(_buttonName))
        {
            ContextMenuCallback(itemInfo);
        }
    }

    private void OnItemDetailPreRequestedUpdate(AddonEvent type, AddonArgs args)
    {
        try
        {
            RewriteShopSellingPrice(args);
        }
        catch (Exception ex)
        {
            Service.PluginLog.Error(ex, "Exception in OnItemTooltip event");
        }
    }

    /// <summary>
    /// 在 ItemDetail 讀字串陣列之前，把「商店販售價格」那一格換成軍票／公會戰績等實際代價。
    /// </summary>
    /// <remarks>
    /// 只寫第 <see cref="ShopSellingPriceStringIndex"/> 格；同一事件 CharacterPanelRefined 寫 7～62、PriceInsight 只動自己的節點，互不覆蓋。
    /// 那一行沒有冒號（不可出售、部分季節道具）就不改。
    /// </remarks>
    private unsafe void RewriteShopSellingPrice(AddonArgs args)
    {
        if (args is not AddonRequestedUpdateArgs updateArgs || updateArgs.StringArrayData == nint.Zero)
        {
            return;
        }

        var itemInfo = ItemLookup.GetItemInfo(Utilities.CorrectItemId((uint)Service.GameGui.HoveredItem));
        if (itemInfo?.NpcInfos == null)
        {
            return;
        }

        var stringArray = ((StringArrayData**)updateArgs.StringArrayData)[(int)StringArrayType.ItemDetail];
        if (stringArray == null || stringArray->StringArray == null || stringArray->Size <= ShopSellingPriceStringIndex)
        {
            return;
        }

        var origPtr = stringArray->StringArray[ShopSellingPriceStringIndex];
        if (!origPtr.HasValue)
        {
            return;
        }

        var origText = SeString.Parse(origPtr.AsSpan()).TextValue;
        var colonIndex = origText.IndexOfAny(['：', ':']);
        if (colonIndex == -1)
        {
            return;
        }

        string costStr;
        switch (itemInfo.Type)
        {
            case ItemType.GcShop:
                var gcVendor = Utilities.PickOwnGcVendor(itemInfo.NpcInfos);
                if (gcVendor == null)
                {
                    return;
                }

                costStr = $"{gcVendor.Costs[0].Item2} x{gcVendor.Costs[0].Item1}";
                break;
            case ItemType.SpecialShop:
                costStr = Loc.Localize("SpecialVendor", "Special Vendor");
                break;
            case ItemType.FcShop:
                var fcVendor = itemInfo.NpcInfos.FirstOrDefault(i => i.Costs is { Count: > 0 });
                if (fcVendor == null)
                {
                    return;
                }

                costStr = $"{Loc.Localize("FcCredits", "FC Credits")} x{fcVendor.Costs[0].Item1}";
                break;
            case ItemType.CollectableExchange:
                costStr = Loc.Localize("CollectablesExchangeReward", "Collectables Exchange Reward");
                break;
            default:
                return;
        }

        SeString newStr = string.Concat(origText.AsSpan(0, colonIndex), ": ", costStr);
        byte[] encoded = [.. newStr.Encode(), 0];
        // suppressUpdates：ItemDetail 本來就要讀這份陣列，不要再排一次更新。
        stringArray->SetValue(ShopSellingPriceStringIndex, encoded, false, true, true);
    }

    private static void ContextMenuCallback(ItemInfo itemInfo)
    {
        // filteredResults allows us to apply filters without modifying core data,
        // itemInfo is initialized once upon plugin load, so a filter would not
        // be able to be unchecked otherwise
        //
        // 🔴 NpcInfos 必須<b>複製</b>而不是共用同一個 List：ApplyFilters() 裡 FilterNoLocationNPCs 與 FilterGCResults
        //    走的是 RemoveAll，共用參考時會把 _itemDataMap 裡的核心資料<b>永久刪掉</b>，取消勾選也救不回來。
        // 🔴 這份複製同時是 IPC 端點 GetItemVendorsWorld 的執行緒安全前提
        //    （它在呼叫端的執行緒上走訪同一條清單），不要改回共用。
        ItemInfo filteredResults = new()
        {
            AchievementDescription = itemInfo.AchievementDescription,
            Id = itemInfo.Id,
            Name = itemInfo.Name,
            Type = itemInfo.Type,
            NpcInfos = [.. itemInfo.NpcInfos],
            SpecialShopCategory = itemInfo.SpecialShopCategory,
        };

        filteredResults.ApplyFilters();

        ResultDisplayHandler(filteredResults);
    }

    private static void ShowMultipleVendors(ItemInfo item)
    {
        _currentItemId = item.Id;
        HighlightOwnedByResultsWindow = true;
        Service.VendorResultsUi.SetItemToDisplay(item);
        Service.VendorResultsUi.IsOpen = true;
        Service.VendorResultsUi.Collapsed = false;
        Service.VendorResultsUi.CollapsedCondition = ImGuiCond.Once;
        Service.HighlightObject.SetNpcInfo([.. item.NpcInfos]);
        Service.HighlightMenus.SetNpcInfo([.. item.NpcInfos]);
        Service.HighlightMenus.SetItemInfo(item);
    }

    private static void ShowSingleVendor(ItemInfo item)
    {
        NpcInfo vendor;
        SeStringBuilder sb = new();
        try
        {
            vendor = item.NpcInfos.First(i => i.Location != null);
        }
        catch (InvalidOperationException)
        {
            _ = sb.AddText(Loc.Localize("NoNpcLocationFound", "No NPCs with a location could be found for "));
            _ = sb.Append(SeString.CreateItemLink(item.Id, false));
            Utilities.OutputChatLine(sb.BuiltString);
            return;
        }

        _ = sb.Append(SeString.CreateItemLink(item.Id, false));
        _ = sb.AddText(Loc.Localize("PurchasedFrom", " can be purchased from "));
        _ = sb.AddUiForeground(Service.Configuration.NPCNameChatColor);
        _ = sb.AddText(vendor.Name);
        _ = sb.AddUiForegroundOff();
        _ = sb.AddText(Loc.Localize("PurchasedAt", " at "));
        if (vendor.Location.TryGetMapCoordinates(out var mapX, out var mapY))
        {
            _ = sb.Append(SeString.CreateMapLink(vendor.Location.TerritoryType, vendor.Location.MapId, mapX, mapY));
        }
        else
        {
            var placeName = vendor.Location.TerritoryExcel.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty;
            _ = sb.AddText($"{placeName} ({Loc.Localize("NoMapCoordinates", "no map coordinates")})");
        }

        Utilities.OutputChatLine(sb.BuiltString);
        // 描邊與染色的結束點＝這件道具進了背包（OnInventoryChanged）；/pvendor 也走這裡，所以在這裡記下。
        _currentItemId = item.Id;
        HighlightOwnedByResultsWindow = false;
        Service.HighlightObject.SetNpcInfo([.. item.NpcInfos]);
        Service.HighlightMenus.SetNpcInfo([.. item.NpcInfos]);
        Service.HighlightMenus.SetItemInfo(item);
    }

    private static void ResultDisplayHandler(ItemInfo item)
    {
        var viewType = Service.Configuration.ResultsViewType;
        if (Service.Configuration.SearchDisplayModifier != VirtualKey.NO_KEY && Service.KeyState.GetRawValue(Service.Configuration.SearchDisplayModifier) == 1)
        {
            viewType = viewType == ResultsViewType.Single ? ResultsViewType.Multiple : ResultsViewType.Single;
        }

        if (viewType == ResultsViewType.Multiple)
        {
            ShowMultipleVendors(item);
        }
        else
        {
            ShowSingleVendor(item);
        }
    }

    #region IDisposable Support

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        // 每一步各自隔離：前一步擲例外（例如 ChatTwo 已不在）不能讓後面的退訂與 IPC 註銷被跳過。
        DisposeStep("ItemVendorLocationIpc", () => Service.ItemVendorLocationIpc.Dispose());
        DisposeStep("ChatTwoIpc", () =>
        {
            Service.ChatTwoIpc.OnOpenChatTwoItemContextMenu -= OnOpenChatTwoItemContextMenu;
            Service.ChatTwoIpc.Disable();
        });
        DisposeStep("AddonLifecycle", () =>
        {
            Service.AddonLifecycle.UnregisterListener(AddonEvent.PreDraw, "MiragePrismPrismItemDetail", OnMiragePrismPrismItemDetailPreDraw);
            Service.AddonLifecycle.UnregisterListener(AddonEvent.PreRequestedUpdate, "ItemDetail", OnItemDetailPreRequestedUpdate);
        });
        DisposeStep("HighlightObject", () => Service.HighlightObject.Dispose());
        DisposeStep("HighlightMenus", () => Service.HighlightMenus.Dispose());
        DisposeStep("CommandManager", () => Service.CommandManager.RemoveHandler(_commandName));
        DisposeStep("ContextMenu", () => Service.ContextMenu.OnMenuOpened -= ContextMenu_OnMenuOpened);
        DisposeStep("UiBuilder", () =>
        {
            Service.Interface.UiBuilder.Draw -= _windowSystem.Draw;
            Service.Interface.UiBuilder.OpenConfigUi -= OnOpenConfigUi;
        });
        DisposeStep("GameInventory", () => Service.GameInventory.InventoryChangedRaw -= OnInventoryChanged);
        DisposeStep("WindowSystem", () => _windowSystem.RemoveAllWindows());
    }

    private static void DisposeStep(string step, System.Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Service.PluginLog.Error(ex, $"卸載步驟 {step} 失敗，其餘步驟照常進行。");
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    #endregion
}