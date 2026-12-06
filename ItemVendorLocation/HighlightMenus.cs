using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ItemVendorLocation.Models;
using Lumina.Excel.Sheets;
using Lumina.Text.Expressions;
using Lumina.Text.ReadOnly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using static System.Net.Mime.MediaTypeNames;

namespace ItemVendorLocation;
internal class HighlightMenus : IDisposable
{
    private NpcInfo[] _npcInfo = [];
    private ItemInfo? _itemInfo = null;
    // 目標道具的比對候選，SetItemInfo 時建好（可能在背景執行緒），每幀只讀。
    private string[] _itemNames = [];
    // 所有商人商店名切好的各段，SetNpcInfo 時建好，每幀只讀（見 ShopNameMatch）。
    private string[] _shopNameSegments = [];
    private const int RowTextBufferLength = 256;

    public HighlightMenus()
    {
        Service.Framework.Update += Framework_OnUpdate;
    }

    private unsafe void Framework_OnUpdate(IFramework framework)
    {
        if (!Service.Configuration.HighlightMenuSelections || _npcInfo == null || _npcInfo.Length == 0)
        {
            return;
        }

        HighlightShopAddon();
        HighlightSelectIconStringAddon();
        HighlightSelectStringAddon();
        HighlightInclusionShopAddon();
        HighlightShopExchangeCurrencyAddon();
        HighlightShopExchangeItemAddon();
        HighlightCollectablesShopAddon();
    }

    // 只在框架執行緒（Framework.Update）用；每個（視窗, 節點）型別不符只記一次。
    private static readonly HashSet<(string Addon, uint NodeId)> ReportedComponentMismatches = [];

    /// <summary>
    /// 取寫死節點 ID 的元件並先比元件型別，不符回 null（呼叫端整段跳過）。
    /// </summary>
    /// <remarks>
    /// 改版把節點換成別種元件時，直接轉型會用錯的版面解參考或寫入（攔不到）；這裡讀元件自己的 ComponentType 擋掉。
    /// <paramref name="alsoAccepted"/> 給繼承 <typeparamref name="T"/> 版面的子型別（List←TreeList、RadioButton←Tab）。
    /// </remarks>
    private static unsafe T* GetTypedComponent<T>(AtkUnitBase* addon, string addonName, uint nodeId, ComponentType expected, ComponentType? alsoAccepted = null)
        where T : unmanaged
    {
        var component = addon->GetComponentByNodeId(nodeId);
        if (component == null)
        {
            return null;
        }

        var info = (AtkUldComponentInfo*)component->UldManager.Objects;
        if (info == null)
        {
            return null;
        }

        var actual = info->ComponentType;
        if (actual == expected || actual == alsoAccepted)
        {
            return (T*)component;
        }

        if (ReportedComponentMismatches.Add((addonName, nodeId)))
        {
            Service.PluginLog.Warning($"[HighlightMenus] {addonName} 節點 {nodeId} 的元件型別是 {actual}，預期 {expected}（遊戲改版換了版面？）：這部分的染色先停用。");
        }

        return null;
    }

    private unsafe void HighlightShopAddon()
    {
        if (_itemInfo == null)
        {
            return;
        }
        var shopAddonPtr = Service.GameGui.GetAddonByName("Shop");
        if (shopAddonPtr == nint.Zero)
        {
            return;
        }


        var shopAddon = (AtkUnitBase*)shopAddonPtr.Address;

        var itemList = GetTypedComponent<AtkComponentList>(shopAddon, "Shop", 16, ComponentType.List, ComponentType.TreeList);
        // 🔴 ItemRendererList 是 AtkComponentList 裡一個獨立的指標欄位,
        // 元件本身取得到不代表清單項目陣列已經配置好。為 null 時 ->ItemRendererList[index]
        // 就是對位址 0 附近解參考,而 ListLength 這時未必是 0(不能靠迴圈跑 0 次擋掉)。
        // AccessViolation 是 corrupted-state exception,try/catch 攔不到,只能事前判空。
        if (itemList == null || itemList->ItemRendererList == null)
        {
            return;
        }

        var itemNames = _itemNames;
        var pick = default(ItemNameMatch.ListPick);

        foreach (uint index in Enumerable.Range(0, itemList->ListLength))
        {
            var listItemRenderer = itemList->ItemRendererList[index].AtkComponentListItemRenderer;

            if (listItemRenderer == null)
            {
                continue;
            }
            var text = (AtkTextNode*)listItemRenderer->GetTextNodeById(3);
            if (text == null)
            {
                continue;
            }
            var itemName = ((ReadOnlySeStringSpan)text->NodeText.AsSpan()).ExtractText();
            // I use a partial matching because I guess item names can be concatenated. I don't think what I came up with
            // is foolproof, but it's good enough for now. I'm trying to figure out if I can use the agent for exact name
            // matches, but what I'm seeing doesn't quite match up with what I see in CS. So until I figure that out, I'm
            // going with this.
            // 截斷符號在不同語系客戶端可能是三個半形句點或全形省略號,兩種都認（見 ItemNameMatch.TryGetTruncatedHead）。
            if (pick.Consider(itemNames, (int)index, itemName, allowTruncated: true) == ItemNameMatch.ListPick.Verdict.Exact)
            {
                // if we ever find an exact match, that must be it, so highlight it and return.
                text->TextColor = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
                text->SetText(itemName);
                return;
            }
        }

        if (pick.Row >= 0)
        {
            var bestMatchIndex = (uint)pick.Row;
            // 🔴 這裡是重新取一次,不能靠上面迴圈判過就當作已經守住:
            // renderer 或文字節點取不到就會裸解參考 NodeText＝AccessViolation。
            var listItemRenderer = itemList->ItemRendererList[bestMatchIndex].AtkComponentListItemRenderer;
            if (listItemRenderer == null)
            {
                return;
            }
            var text = (AtkTextNode*)listItemRenderer->GetTextNodeById(3);
            if (text == null)
            {
                return;
            }
            var itemName = ((ReadOnlySeStringSpan)text->NodeText.AsSpan()).ExtractText();
            text->TextColor = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
            // strangely, it doesn't seem like the list gets its color updated until we set the text below
            text->SetText(itemName);
        }
    }

    private unsafe void HighlightSelectIconStringAddon()
    {
        var selectIconStringAddonPtr = Service.GameGui.GetAddonByName("SelectIconString");

        if (selectIconStringAddonPtr == nint.Zero)
        {
            return;
        }

        var selectIconStringAddon = (AtkUnitBase*)selectIconStringAddonPtr.Address;

        var componentList = selectIconStringAddon->GetComponentListById(3);

        // 🔴 元件非 null 不代表 ItemRendererList 陣列已配置,少判這一層就是裸解參考。
        if (componentList == null || componentList->ItemRendererList == null)
        {
            return;
        }

        var segments = _shopNameSegments;
        if (segments.Length == 0)
        {
            return;
        }

        Span<char> buffer = stackalloc char[RowTextBufferLength];
        for (var index = 0; index < componentList->ListLength; index++)
        {
            var listItemRenderer = componentList->ItemRendererList[index].AtkComponentListItemRenderer;
            if (listItemRenderer == null)
            {
                continue;
            }
            var text = (AtkTextNode*)listItemRenderer->GetTextNodeById(2);
            if (text == null)
            {
                continue;
            }
            if (RowMatchesShopName(text, segments, buffer))
            {
                text->TextColor = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
                return;
            }
        }
    }

    /// <summary>
    /// 列文字（剝法與 Lumina <c>ExtractText()</c> 逐字相同）等於某個商店名段落。
    /// 🔴 兩端剝 SeString 的實作必須是同一套：ShopName 是 ExtractText() 從資料表建的，改用 Utf8String.ToString()
    /// 會讓帶 payload（連字符、換行、不斷行空格）的列恆不相等，而且不擲例外、不寫 log。
    /// </summary>
    private static unsafe bool RowMatchesShopName(AtkTextNode* text, string[] segments, Span<char> buffer)
    {
        var span = (ReadOnlySeStringSpan)text->NodeText.AsSpan();
        var length = ShopNameMatch.ExtractTextInto(span, buffer);
        return length >= 0
            ? ShopNameMatch.Contains(segments, buffer[..length])
            : ShopNameMatch.Contains(segments, span.ExtractText());
    }

    private unsafe void HighlightSelectStringAddon()
    {
        var selectIconStringAddonPtr = Service.GameGui.GetAddonByName("SelectString");

        if (selectIconStringAddonPtr == nint.Zero)
        {
            return;
        }

        var selectIconStringAddon = (AtkUnitBase*)selectIconStringAddonPtr.Address;

        var componentList = selectIconStringAddon->GetComponentListById(3);

        // 🔴 元件非 null 不代表 ItemRendererList 陣列已配置,少判這一層就是裸解參考。
        if (componentList == null || componentList->ItemRendererList == null)
        {
            return;
        }

        var segments = _shopNameSegments;
        if (segments.Length == 0)
        {
            return;
        }

        Span<char> buffer = stackalloc char[RowTextBufferLength];
        for (var index = 0; index < componentList->ListLength; index++)
        {
            var listItemRenderer = componentList->ItemRendererList[index].AtkComponentListItemRenderer;
            if (listItemRenderer == null)
            {
                continue;
            }
            var text = (AtkTextNode*)listItemRenderer->GetTextNodeById(2);
            if (text == null)
            {
                continue;
            }
            if (RowMatchesShopName(text, segments, buffer))
            {
                text->TextColor = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
                return;
            }
        }
    }

    private unsafe void HighlightInclusionShopAddon()
    {
        var inclusionShopAddonPtr = Service.GameGui.GetAddonByName("InclusionShop");

        if (inclusionShopAddonPtr == nint.Zero)
        {
            return;
        }

        var inclusionShopAddon = (AtkUnitBase*)inclusionShopAddonPtr.Address;

        var category = GetTypedComponent<AtkComponentDropDownList>(inclusionShopAddon, "InclusionShop", 7, ComponentType.DropDownList);
        var subcategory = GetTypedComponent<AtkComponentDropDownList>(inclusionShopAddon, "InclusionShop", 9, ComponentType.DropDownList);
        var itemList = GetTypedComponent<AtkComponentTreeList>(inclusionShopAddon, "InclusionShop", 19, ComponentType.TreeList);

        if (category == null || subcategory == null)
        {
            return;
        }

        HighlightShopNameInDropDownList(category);
        HighlightShopNameInDropDownList(subcategory);

        if (itemList == null)
        {
            return;
        }

        HighlightItemInTreeList(itemList, 5, 0);
    }

    /// <summary>
    /// 樹狀清單裡把目標道具那一列染色：Singular 整句相等的列優先，否則 Name 整句相等的第一列。
    /// 文字節點指標只在這一次呼叫內使用。
    /// </summary>
    private unsafe void HighlightItemInTreeList(AtkComponentTreeList* itemList, uint textNodeId, uint altTextNodeId)
    {
        var itemNames = _itemNames;
        var pick = default(ItemNameMatch.ListPick);
        AtkTextNode* fallback = null;
        var fallbackName = string.Empty;
        var index = 0;
        foreach (var item in itemList->Items)
        {
            var row = index++;
            var listItemRenderer = item.Value->Renderer;
            if (listItemRenderer == null)
            {
                continue;
            }
            var text = (AtkTextNode*)listItemRenderer->GetTextNodeById(textNodeId);
            if (text == null && altTextNodeId != 0)
            {
                text = (AtkTextNode*)listItemRenderer->GetTextNodeById(altTextNodeId);
            }
            if (text == null)
            {
                continue;
            }
            var itemName = ((ReadOnlySeStringSpan)text->NodeText.AsSpan()).ExtractText();
            switch (pick.Consider(itemNames, row, itemName, allowTruncated: false))
            {
                case ItemNameMatch.ListPick.Verdict.Exact:
                    HighlightItemText(text, itemName);
                    return;
                case ItemNameMatch.ListPick.Verdict.Fallback:
                    fallback = text;
                    fallbackName = itemName;
                    break;
            }
        }

        if (fallback != null && pick.Row >= 0)
        {
            HighlightItemText(fallback, fallbackName);
        }
    }

    private static unsafe void HighlightItemText(AtkTextNode* text, string itemName)
    {
        text->TextColor = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        // strangely, it doesn't seem like the list gets its color updated until we set the text below
        text->SetText(itemName);
    }

    /// <summary>
    /// 把下拉清單裡符合商店名的項目染色（category／subcategory 兩個下拉清單共用）。
    /// AtkComponentDropDownList.List 是獨立的指標欄位：元件取得到不代表清單已經建好，
    /// 為 null 時 -&gt;ListLength／-&gt;ItemRendererList 等同對位址 0 解參考
    /// （AccessViolation 是 corrupted-state exception，本方法裡的 try/catch 攔不到）。
    /// </summary>
    private unsafe void HighlightShopNameInDropDownList(AtkComponentDropDownList* dropDownList)
    {
        if (dropDownList == null)
        {
            return;
        }

        var list = dropDownList->List;
        if (list == null || list->ItemRendererList == null)
        {
            return;
        }

        var segments = _shopNameSegments;
        if (segments.Length == 0)
        {
            return;
        }

        Span<char> buffer = stackalloc char[RowTextBufferLength];
        for (var index = 0; index < list->ListLength; index++)
        {
            var listItemRenderer = list->ItemRendererList[index].AtkComponentListItemRenderer;
            if (listItemRenderer == null)
            {
                continue;
            }
            var text = (AtkTextNode*)listItemRenderer->GetTextNodeById(4);
            if (text == null)
            {
                continue;
            }
            if (RowMatchesShopName(text, segments, buffer))
            {
                text->TextColor = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
                break;
            }
        }
    }

    /// <summary>
    /// 把分頁節點的文字染成指定顏色。
    /// 分頁節點本身、單選按鈕元件、id 2 的文字節點三層都可能取不到，
    /// 任一層為 null 還往下解參考就是 AccessViolation（攔不到）。
    /// </summary>
    private static unsafe void HighlightTabText(AtkResNode* tab, Vector4 color)
    {
        if (tab == null)
        {
            return;
        }

        var radioButton = tab->GetAsAtkComponentRadioButton();
        if (radioButton == null)
        {
            return;
        }

        var text = radioButton->GetTextNodeById(2);
        if (text == null)
        {
            return;
        }

        text->TextColor = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(color);
    }

    private unsafe void HighlightShopExchangeCurrencyAddon()
    {
        var shopExchangeCurrencyAddonPtr = Service.GameGui.GetAddonByName("ShopExchangeCurrency");

        if (shopExchangeCurrencyAddonPtr == nint.Zero)
        {
            return;
        }

        var shopExchangeCurrencyAddon = (AtkUnitBase*)shopExchangeCurrencyAddonPtr.Address;


        // highlight tab
        var tabs = (AtkResNode*)shopExchangeCurrencyAddon->GetNodeById(7);

        if (tabs != null)
        {
            // 分頁是一條兄弟節點鏈：ChildNode 可能是 null，PrevSiblingNode 也可能提前到底。
            // 每一跳都要先判 null 才能取下一跳。
            AtkResNode* othersTab = tabs->ChildNode;
            AtkResNode* accessoriesTab = othersTab != null ? othersTab->PrevSiblingNode : null;
            AtkResNode* armorTab = accessoriesTab != null ? accessoriesTab->PrevSiblingNode : null;
            AtkResNode* weaponsTab = armorTab != null ? armorTab->PrevSiblingNode : null;
            if (_itemInfo?.SpecialShopCategory == 4)
            {
                HighlightTabText(othersTab, Service.Configuration.ShopHighlightColor);
            }
            if (_itemInfo?.SpecialShopCategory == 3)
            {
                HighlightTabText(accessoriesTab, Service.Configuration.ShopHighlightColor);
            }
            if (_itemInfo?.SpecialShopCategory == 2)
            {
                HighlightTabText(armorTab, Service.Configuration.ShopHighlightColor);
            }
            if (_itemInfo?.SpecialShopCategory == 1)
            {
                HighlightTabText(weaponsTab, Service.Configuration.ShopHighlightColor);
            }
        }

        // highlight item in list
        var itemList = GetTypedComponent<AtkComponentTreeList>(shopExchangeCurrencyAddon, "ShopExchangeCurrency", 19, ComponentType.TreeList);

        if (itemList == null)
        {
            itemList = GetTypedComponent<AtkComponentTreeList>(shopExchangeCurrencyAddon, "ShopExchangeCurrency", 20, ComponentType.TreeList);
        }

        if (itemList == null)
        {
            return;
        }

        HighlightItemInTreeList(itemList, 3, 8);
    }

    private unsafe void HighlightShopExchangeItemAddon()
    {
        var shopExchangeItemAddonPtr = Service.GameGui.GetAddonByName("ShopExchangeItem");

        if (shopExchangeItemAddonPtr == nint.Zero)
        {
            return;
        }

        var shopExchangeItemAddon = (AtkUnitBase*)shopExchangeItemAddonPtr.Address;

        var itemList = GetTypedComponent<AtkComponentTreeList>(shopExchangeItemAddon, "ShopExchangeItem", 20, ComponentType.TreeList);

        if (itemList == null)
        {
            return;
        }

        HighlightItemInTreeList(itemList, 7, 0);
    }

    private unsafe void HighlightCollectablesShopAddon()
    {
        var collectablesShopAddonPtr = Service.GameGui.GetAddonByName("CollectablesShop");

        if (collectablesShopAddonPtr == nint.Zero)
        {
            return;
        }

        var collectablesShopAddon = (AtkUnitBase*)collectablesShopAddonPtr.Address;

        // ShopName 是以 client 語言讀出來的(見 ItemLookup.AddItem.AddCollectablesShop),台服是繁中,
        // 比對英文字面會靜默找不到 ⇒ 兌換商店的職業分類高亮完全不作用。
        // 改用遊戲自己的 ClassJob 表(語言由 client 決定)解析括號內的職業名。
        NpcInfo? shop = null;
        uint nodeId = 0;
        foreach (var candidate in _npcInfo)
        {
            var resolved = ResolveCollectablesShopNodeId(candidate.ShopName);
            if (resolved == null)
            {
                continue;
            }
            shop = candidate;
            nodeId = resolved.Value;
            break;
        }

        if (shop == null || shop.Costs == null || shop.Costs.Count == 0)
        {
            return;
        }

        // 這個字串是我們自己在 AddCollectablesShop 組出來的英文格式,不是遊戲顯示文字。
        var itemCost = shop.Costs[0].Item2.Split(" min ")[0];

        var radioButton = GetTypedComponent<AtkComponentRadioButton>(collectablesShopAddon, "CollectablesShop", nodeId, ComponentType.RadioButton, ComponentType.Tab);
        if (radioButton == null || radioButton->ButtonBGNode == null)
        {
            return;
        }
        radioButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);

        var itemList = GetTypedComponent<AtkComponentTreeList>(collectablesShopAddon, "CollectablesShop", 28, ComponentType.TreeList);

        if (itemList == null)
        {
            return;
        }

        foreach (var item in itemList->Items)
        {
            var listItemRenderer = item.Value->Renderer;
            if (listItemRenderer == null)
            {
                continue;
            }
            var text = (AtkTextNode*)listItemRenderer->GetTextNodeById(4);
            if (text == null)
            {
                continue;
            }
            var itemName = ((ReadOnlySeStringSpan)text->NodeText.AsSpan()).ExtractText().Split(" ")[0];
            if (itemName == itemCost)
            {
                text->TextColor = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
                // strangely, it doesn't seem like the list gets its color updated until we set the text below
                text->SetText(((ReadOnlySeStringSpan)text->NodeText.AsSpan()).ExtractText());
                return;
            }
        }

        //var carpenterButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(3);
        //carpenterButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var blacksmithButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(4);
        //blacksmithButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var armorerButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(5);
        //armorerButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var goldsmithButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(6);
        //goldsmithButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var leatherworkerButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(7);
        //leatherworkerButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var weaverButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(8);
        //weaverButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var alchemistButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(9);
        //alchemistButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var culinarianButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(10);
        //culinarianButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var minerButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(11);
        //minerButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var botanistButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(12);
        //botanistButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //var fisherButton = (AtkComponentRadioButton*)collectablesShopAddon->GetComponentByNodeId(13);
        //fisherButton->ButtonBGNode->Color = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);


        //var itemList = (AtkComponentTreeList*)collectablesShopAddon->GetComponentByNodeId(28);

        //if (itemList == null)
        //{
        //    return;
        //}

        //foreach (var item in itemList->Items)
        //{
        //    var listItemRenderer = item.Value->Renderer;
        //    if (listItemRenderer == null)
        //    {
        //        continue;
        //    }
        //    var text = (AtkTextNode*)listItemRenderer->GetTextNodeById(7);
        //    if (text == null)
        //    {
        //        continue;
        //    }
        //    var itemName = SeString.Parse(text->GetText()).TextValue;
        //    if (itemName == _itemName)
        //    {
        //        text->TextColor = Dalamud.Utility.Numerics.VectorExtensions.ToByteColor(Service.Configuration.ShopHighlightColor);
        //        // strangely, it doesn't seem like the list gets its color updated until we set the text below
        //        text->SetText(SeString.Parse(text->GetText()).TextValue);
        //    }
        //}
    }

    /// <summary>
    ///     CollectablesShop 收藏品交易視窗裡,每個職業的單選按鈕節點 ID。
    ///     鍵是 ClassJob 的 RowId(木工師 8 ~ 漁師 18)。
    /// </summary>
    private static readonly Dictionary<uint, uint> CollectablesShopNodeIdByClassJob = new()
    {
        [8] = 3,   // 木工師 / Carpenter
        [9] = 4,   // 鍛造師 / Blacksmith
        [10] = 5,  // 甲冑師 / Armorer
        [11] = 6,  // 金工師 / Goldsmith
        [12] = 7,  // 皮革師 / Leatherworker
        [13] = 8,  // 裁縫師 / Weaver
        [14] = 9,  // 鍊金術師 / Alchemist
        [15] = 10, // 烹調師 / Culinarian
        [16] = 11, // 採掘師 / Miner
        [17] = 12, // 園藝師 / Botanist
        [18] = 13, // 漁師 / Fisher
    };

    /// <summary>
    ///     從 <see cref="NpcInfo.ShopName" /> 的第二行解析出收藏品交易的職業分頁節點 ID。
    /// </summary>
    /// <remarks>
    ///     ShopName 的格式是「{CollectablesShop.Name}\n{CollectablesShopItemGroup.Name}」,
    ///     兩者都是以 client 語言讀出的遊戲顯示文字。第二行結尾會帶括號職業名,例如
    ///     英文「Oddly Specific Materials Exchange (Carpenter)」、
    ///     台服「交換最終改良用材料（木工師）」。因此只認括號內容,再用遊戲自己的
    ///     ClassJob 表比對——語言由 client 決定,不需要任何寫死的語系字面。
    ///     比不到時才退回上游原本的英文列舉名(Carpenter / Carpentry / ...)。
    /// </remarks>
    private static uint? ResolveCollectablesShopNodeId(string? shopName)
    {
        if (string.IsNullOrEmpty(shopName))
        {
            return null;
        }

        var lines = shopName.Split('\n');
        var group = lines.Length > 1 ? lines[1] : lines[0];

        var open = group.LastIndexOfAny(['(', '（']);
        if (open < 0)
        {
            return null;
        }

        var close = group.IndexOfAny([')', '）'], open + 1);
        var suffix = (close < 0 ? group[(open + 1)..] : group[(open + 1)..close]).Trim();
        if (suffix.Length == 0)
        {
            return null;
        }

        var classJobs = Service.DataManager.GetExcelSheet<ClassJob>();
        if (classJobs != null)
        {
            foreach (var (classJobRowId, nodeId) in CollectablesShopNodeIdByClassJob)
            {
                var row = classJobs.GetRowOrDefault(classJobRowId);
                if (row == null)
                {
                    continue;
                }
                var name = row.Value.Name.ExtractText();
                if (!string.IsNullOrEmpty(name) && string.Equals(name, suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return nodeId;
                }
            }
        }

        // 後備:上游原本的英文列舉名。
        var names = Enum.GetNames<CollectablesShopIconIndex>();
        var index = Array.FindIndex(names, e => string.Equals(e, suffix, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            return (uint)Enum.GetValues<CollectablesShopIconIndex>()[index];
        }

        return null;
    }

    public void SetNpcInfo(NpcInfo[] npcInfos)
    {
        _shopNameSegments = ShopNameMatch.Segments(npcInfos.Select(n => n?.ShopName));
        _npcInfo = npcInfos;
    }

    public void SetItemInfo(ItemInfo item)
    {
        _itemNames = BuildItemNames(item);
        _itemInfo = item;
    }

    public void ClearAllInfo()
    {
        _npcInfo = [];
        _itemInfo = null;
        _itemNames = [];
        _shopNameSegments = [];
    }

    // 商店清單顯示的可能是 Singular 也可能是 Name（台服兩欄有 20 列不同），兩個都當候選。
    private static string[] BuildItemNames(ItemInfo item)
    {
        var row = Service.DataManager.GetExcelSheet<Item>().GetRowOrDefault(item.Id);
        return row is { } r
            ? ItemNameMatch.Candidates(r.Name.ExtractText(), r.Singular.ExtractText())
            : ItemNameMatch.Candidates(item.Name, null);
    }

    public void Dispose()
    {
        Service.Framework.Update -= Framework_OnUpdate;
    }
}