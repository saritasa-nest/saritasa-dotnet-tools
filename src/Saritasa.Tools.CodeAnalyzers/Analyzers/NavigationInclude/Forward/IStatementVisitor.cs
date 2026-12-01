using Microsoft.CodeAnalysis.FlowAnalysis;

namespace Saritasa.Tools.CodeAnalyzers.Analyzers.NavigationInclude.Forward;

/// <summary>
/// Receives each statement of a body with the state before it.
/// </summary>
/// <typeparam name="TState">State the pass computed.</typeparam>
internal interface IStatementVisitor<TState>
    where TState : class, IForwardPassState<TState>
{
    /// <summary>
    /// Called for each statement of a reached block, in execution order.
    /// </summary>
    /// <param name="block">Block.</param>
    /// <param name="statement">Statement and its position.</param>
    /// <param name="stateBefore">State before the statement; valid only during the call.</param>
    void VisitStatement(BasicBlock block, in IndexedStatement statement, TState stateBefore);

    /// <summary>
    /// Called for a block the pass never reached: dead code, and catch or finally for now.
    /// </summary>
    /// <param name="block">Block.</param>
    void VisitUnreachedBlock(BasicBlock block);
}
