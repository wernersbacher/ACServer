using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssettoServer.Server.Configuration;
using Microsoft.Extensions.Hosting;

namespace AssettoServer.Server.UserGroup;

public class FileBasedUserGroupProvider : IHostedService, IUserGroupProvider
{
    private readonly Dictionary<string, FileBasedUserGroup> _userGroups = new();

    public FileBasedUserGroupProvider(ACServerConfiguration configuration, FileBasedUserGroup.Factory fileBasedUserGroupFactory)
    {
        foreach ((string name, string path) in configuration.Extra.UserGroups)
        {
            _userGroups.Add(name, fileBasedUserGroupFactory(name, path));
        }
    }

    public IUserGroup? Resolve(string name)
    {
        return _userGroups.TryGetValue(name, out var group) ? group : null;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var group in _userGroups.Values)
        {
            await group.LoadAsync();
        }
    }

    // Autofac disposes the groups with the host container, after hosted services such as Kestrel have stopped.
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
