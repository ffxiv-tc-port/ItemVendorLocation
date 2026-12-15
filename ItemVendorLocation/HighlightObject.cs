using System;
using System.Linq;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using ItemVendorLocation.Models;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace ItemVendorLocation;

internal class HighlightObject : IDisposable
{
    private NpcInfo[] _npcInfo = [];
    private uint[] _targetNpcDataId = [];
    private DateTime _lastUpdateTime = DateTime.Now;

    public HighlightObject()
    {
        Service.Framework.Update += Framework_OnUpdate;
    }

    private void Framework_OnUpdate(IFramework framework)
    {
        //we want to update every 300 ms
        if (DateTime.Now - _lastUpdateTime <= TimeSpan.FromMilliseconds(300))
        {
            return;
        }

        _lastUpdateTime = DateTime.Now;

        if (!Service.Configuration.HighlightSelectedNpc || _npcInfo == null)
        {
            return;
        }

        ToggleHighlight(true);
    }

    public void SetNpcInfo(NpcInfo[] npcInfos)
    {
        _ = Service.Framework.Run(() =>
        {
            // 排進框架執行緒的工作不隨卸載取消：卸載後才輪到的那一次什麼都不做，免得重新描邊。
            if (_disposed)
            {
                return;
            }

            // before we update, we want to know if the previous npc object is still valid
            if (_targetNpcDataId.Any(n => n > 0))
            {
                ToggleHighlight(false);
            }

            foreach (var npcInfo in npcInfos)
            {
                Service.PluginLog.Debug($"Setting npc info for HighlightObject. {npcInfo.Id} / {npcInfo.Name}");
            }
            _targetNpcDataId = npcInfos.Select(n => n.Id).ToArray();
            _npcInfo = npcInfos;
        });
    }

    public void ClearNpcInfo()
    {
        ToggleHighlight(false);
        _npcInfo = [];
        _targetNpcDataId = [];
    }

    public unsafe void ToggleHighlight(bool on)
    {
        if (_targetNpcDataId.All(n => n == 0))
        {
            return;
        }

        var targets = _targetNpcDataId;
        var color = on ? Service.Configuration.HighlightColor : ObjectHighlightColor.None;
        foreach (var gameObject in Service.ObjectTable)
        {
            if (!gameObject.IsValid())
            {
                continue;
            }

            var obj = (GameObject*)gameObject.Address;
            if (targets.Contains(obj->BaseId))
            {
                obj->Highlight(color);
            }
        }
    }

    private volatile bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        Service.Framework.Update -= Framework_OnUpdate;

        // 卸載時把已描邊的 NPC 還原；只在框架執行緒、遊戲沒有正在關閉時做（物件表此時才可安全走訪）。
        if (!Service.Framework.IsInFrameworkUpdateThread || Service.Framework.IsFrameworkUnloading)
        {
            return;
        }

        try
        {
            ToggleHighlight(false);
        }
        catch (Exception ex)
        {
            Service.PluginLog.Warning(ex, "卸載時還原 NPC 描邊失敗");
        }
    }
}