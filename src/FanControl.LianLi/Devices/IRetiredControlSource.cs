using System.Collections.Generic;

namespace FanControl.LianLi.Devices;

/// <summary>
/// A controller that has a channel which is no control by design, though an earlier build of the plugin
/// showed one for it: that control is not kept for a fan that may come back, as a missing one's is, but
/// dropped at once.
/// </summary>
internal interface IRetiredControlSource {
    /// <summary>The control ids an earlier build registered that this controller never will.</summary>
    IReadOnlyCollection<string> RetiredControlIds { get; }
}
