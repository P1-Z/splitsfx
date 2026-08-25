using System.Collections.ObjectModel;
using SplitSfx.Core;

namespace SplitSfx.App;

public sealed class DirectoryNode
{
    public required string DisplayName { get; init; }
    public required string FullPath { get; init; }
    public required long RootId { get; init; }
    public LibraryRoot? Root { get; init; }
    public ObservableCollection<DirectoryNode> Children { get; } = [];
    public string Prefix => Root is null ? "└" : Root.IsAvailable ? "▣" : "□";
    public string Availability => Root is { IsAvailable: false } ? "  OFFLINE" : string.Empty;
}
