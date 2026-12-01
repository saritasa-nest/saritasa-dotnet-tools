using Microsoft.CodeAnalysis;

namespace Saritasa.Tools.CodeAnalyzers.Analyzers.NavigationInclude.Forward;

/// <summary>
/// A state that a forward pass carries through a body.
/// </summary>
/// <typeparam name="TState">The state type itself.</typeparam>
internal interface IForwardPassState<TState>
    where TState : class, IForwardPassState<TState>
{
    /// <summary>
    /// Returns an independent copy.
    /// </summary>
    /// <returns>Copy.</returns>
    TState Copy();

    /// <summary>
    /// The transfer function of one statement or branch value: applies it to this state in place.
    /// </summary>
    /// <param name="statement">Statement.</param>
    void Transfer(IOperation statement);

    /// <summary>
    /// Joins a state arriving at the block into this one. It may change this state only finitely many times, or
    /// the pass never ends.
    /// </summary>
    /// <param name="incoming">Arriving state.</param>
    /// <returns>Whether this state changed.</returns>
    JoinResult Join(TState incoming);
}

/// <summary>
/// Result of <see cref="IForwardPassState{TState}.Join"/>.
/// </summary>
internal enum JoinResult
{
    /// <summary>
    /// Nothing new arrived.
    /// </summary>
    Unchanged,

    /// <summary>
    /// The state grew, so its block runs again.
    /// </summary>
    Changed,
}
