using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AssettoServer.Utils;
using IniParser;
using IniParser.Model;
using JetBrains.Annotations;
using Serilog;

namespace AssettoServer.Server.Configuration.Kunos;

[UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
public class EntryList
{
    [IniSection("CAR")] public IReadOnlyList<Entry> Cars { get; init; } = new List<Entry>();
    
    [UsedImplicitly(ImplicitUseKindFlags.Assign, ImplicitUseTargetFlags.WithMembers)]
    public class Entry
    {
        [IniField("MODEL")] public string Model { get; init; } = "";
        [IniField("SKIN")] public string? Skin { get; init; }
        [IniField("SPECTATOR_MODE")] public int SpectatorMode { get; init; }
        [IniField("BALLAST")] public float Ballast { get; init; }
        [IniField("RESTRICTOR")] public int Restrictor { get; init; }
        [IniField("DRIVERNAME")] public string? DriverName { get; init; }
        [IniField("TEAM")] public string? Team { get; init; }        
        [IniField("FIXED_SETUP")] public string? FixedSetup { get; init; } = null;
        [IniField("GUID")] public string Guid { get; init; } = "";
        [IniField("AI")] public AiMode AiMode { get; internal set; } = AiMode.None;
        [IniField("LEGAL_TYRES")] public string? LegalTyres { get; init; }

        /// <summary>The drivers in <see cref="Guid"/>. Can be empty for a reserved slot, see <see cref="IsReserved"/>.</summary>
        public IReadOnlyList<ulong> AllowedGuids { get; private set; } = [];

        /// <summary>Whether only <see cref="AllowedGuids"/> get the slot, nobody if none of them is readable.</summary>
        public bool IsReserved => !string.IsNullOrWhiteSpace(Guid);

        /// <summary>See <see cref="EntryCar.IsSpectator"/>.</summary>
        public bool IsSpectator => SpectatorMode != 0;

        /// <summary>Whether <see cref="Guid"/> lets this player into the slot. There is no exception for admins.</summary>
        public bool Allows(ulong guid) => !IsReserved || AllowedGuids.Contains(guid);

        /// <summary>Reads <see cref="Guid"/> (<c>a;b</c>). A constructor would run before the field is set.</summary>
        internal void ReadAllowedGuids(int slot)
        {
            if (!IsReserved) return;

            var guids = new List<ulong>();
            var unreadable = new List<string>();
            foreach (string part in Guid.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (ulong.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out ulong guid) && guid != 0)
                    guids.Add(guid);
                else
                    unreadable.Add(part);
            }

            AllowedGuids = guids;
            if (unreadable.Count == 0 && guids.Count > 0) return;

            if (IsSpectator)
                throw new ConfigurationException($"Invalid GUID '{Guid}' of the spectator slot CAR_{slot} in the entry list");
            if (guids.Count > 0)
                Log.Warning("Entry list slot CAR_{Slot} ({Model}): ignoring the unreadable GUID {Unreadable}, the slot is reserved for the others", slot, Model, unreadable);
            else
                Log.Warning("Entry list slot CAR_{Slot} ({Model}): GUID={Guid} contains no readable SteamID64. The slot stays reserved, nobody can join it", slot, Model, Guid);
        }
    }
    
    public static EntryList FromFile(string path)
    {
        var parser = new LaxFileIniDataParser();
        var data = parser.ReadFile(path);
        var res = data.DeserializeObject<EntryList>();
        for (int i = 0; i < res.Cars.Count; i++)
            res.Cars[i].ReadAllowedGuids(i);

        int skippedIndex = -1;
        outer: for (int i = res.Cars.Count; i < 255; i++)
        {
            switch (data.Sections.ContainsSection($"CAR_{i}"))
            {
                case false when skippedIndex < 0:
                    skippedIndex = i;
                    break;
                case true when skippedIndex >= 0:
                    Log.Warning("Entry list index {Index} skipped. Any entry after this will be ignored", skippedIndex);
                    break outer;
            }
        }
        
        if (res.Cars.Count == 0)
            throw new ConfigurationException("Entry list must contain one or more entries");
        
        return res;
    }
}
