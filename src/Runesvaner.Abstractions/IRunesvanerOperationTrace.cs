namespace Runesvaner;

/// <summary>
/// A request that contains other recorded requests, such as an agent turn that runs model calls, tool
/// invocations, and retrievals. Children stay separate records linked by
/// <see cref="RunesvanerRequestRecord.ParentRequestId"/>, and each child's measured duration is added to the
/// parent as a segment, so the parent shows where the step spent its time without hiding the children
/// (docs/06-observability-model.md §11 lists <c>runesvaner.parent_request_id</c> for exactly this).
/// </summary>
/// <remarks>
/// Deliberately distinct from an inline scope opened by `RunesvanerRequestContext.Begin`, whose
/// purpose is to make one logical request one record; a nested chat or vector call inside such a scope is
/// folded into the parent and never appears on its own. A trace is for the opposite case, where folding
/// children away hides the thing an operator needs - the retrieval or tool call that dominates the turn.
/// </remarks>
public interface IRunesvanerOperationTrace : IDisposable
{
    /// <summary>Gets the identifier children of this step are linked to.</summary>
    string RequestId { get; }

    /// <summary>Begins a child request linked to this step.</summary>
    /// <param name="info">The child request information; its parent identifier is filled in.</param>
    /// <returns>The child scope. Disposing it completes the child record.</returns>
    IRunesvanerRequest StartChild(RunesvanerRequestInfo info);

    /// <summary>
    /// Times one tool or function invocation, which no chat or vector decorator can observe because the tool
    /// body runs in application code between model calls. Wrap the body in a <c>using</c> block: the step is
    /// recorded when it is disposed, whether it returned or threw.
    /// </summary>
    /// <param name="toolName">
    /// Tool name, recorded as a tag on the step. Names are never published as metric labels - docs/06 §9.2
    /// allows <c>tool.name</c> as a label only when cardinality is bounded, and tool names are arbitrary
    /// application strings.
    /// </param>
    /// <returns>A disposable timing handle.</returns>
    IDisposable StartTool(string toolName);
}
