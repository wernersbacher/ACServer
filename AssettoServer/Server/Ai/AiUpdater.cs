using System;

namespace AssettoServer.Server.Ai;

public class AiUpdater
{
    private readonly EntryCarManager _entryCarManager;
    private readonly ACServer _server;

    public AiUpdater(EntryCarManager entryCarManager, ACServer server)
    {
        _entryCarManager = entryCarManager;
        _server = server;
        server.Update += OnUpdate;
    }
    
    private void OnUpdate(object sender, EventArgs args)
    {
        if (!_server.IsAiUpdateDue) return;

        for (var i = 0; i < _entryCarManager.EntryCars.Length; i++)
        {
            var entryCar = _entryCarManager.EntryCars[i];
            if (entryCar.AiControlled)
            {
                entryCar.AiUpdate();
            }
        }
    }
}
