#if TOOLS
using Godot;

namespace VoxelKit.Engine;

/// <summary>
/// Editor entry point of the add-on. VoxelKit registers no custom types or tools: everything is created from code, so
/// enabling the plugin only makes the add-on visible in the project settings.
/// </summary>
[Tool]
public partial class VoxelKitPlugin : EditorPlugin
{
}
#endif
