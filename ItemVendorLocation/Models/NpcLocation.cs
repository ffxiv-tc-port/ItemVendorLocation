using Lumina.Excel.Sheets;
using System;

namespace ItemVendorLocation.Models
{
    public class NpcLocation
    {
        /// <summary>
        /// 建表時另外解出來的「這個 NPC 實際站在哪一張圖上」;沒解出來就是
        /// <see langword="null"/>,那時一律退回區域的預設地圖。
        /// </summary>
        private readonly Map? _map;

        public NpcLocation(float x, float y, TerritoryType territoryType, Map? map = null)
        {
            X = x;
            Y = y;
            TerritoryExcel = territoryType;
            _map = map;
            MapId = map?.RowId ?? territoryType.Map.RowId;
        }

        public TerritoryType TerritoryExcel { get; set; }

        /// <summary>
        /// 地圖座標；地圖解不開回 <see langword="false"/>、座標給 0（呼叫端要當「不知道」，不能當原點）。
        /// </summary>
        /// <remarks>換算必須用 <see cref="MapId"/> 那張圖（可能不是區域預設地圖），用錯圖算得出來、不報錯、就是偏掉。</remarks>
        public bool TryGetMapCoordinates(out float mapX, out float mapY)
        {
            if ((_map ?? TerritoryExcel.Map.ValueNullable) is not { } map)
            {
                mapX = 0;
                mapY = 0;
                return false;
            }

            mapX = ToMapCoordinate(X, map.SizeFactor, map.OffsetX);
            mapY = ToMapCoordinate(Y, map.SizeFactor, map.OffsetY);
            return true;
        }

        public float X { get; }
        public float Y { get; }
        public uint TerritoryType => TerritoryExcel.RowId;
        public uint MapId { get; }

        // TODO: This needs to be removed. This is an exact duplicate of Dalamud/Game/Text/SeStringHandling/Payloads/MapLinkPayload#ConvertRawPositionToMapCoordinate.cs
        private static float ToMapCoordinate(float val, float scale, short offset)
        {
            var c = scale / 100.0f;

            val = (val + offset) * c;

            return (41.0f / c * ((val + 1024.0f) / 2048.0f)) + 1;
        }
    }
}