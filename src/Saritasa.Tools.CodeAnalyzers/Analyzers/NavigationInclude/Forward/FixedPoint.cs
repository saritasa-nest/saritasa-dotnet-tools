using Microsoft.CodeAnalysis.FlowAnalysis;

namespace Saritasa.Tools.CodeAnalyzers.Analyzers.NavigationInclude.Forward;

/// <summary>
/// The final in-state of every reached block, see <see cref="ForwardPass.FindFixedPoint{TState}"/>.
/// </summary>
/// <typeparam name="TState">State the pass computes.</typeparam>
internal sealed class FixedPoint<TState>
    where TState : class, IForwardPassState<TState>
{
    private readonly ControlFlowGraph graph;

    // By block ordinal; null for a block the pass never reached.
    private readonly TState?[] inStates;

    /// <summary>
    /// Initializes the result of a pass.
    /// </summary>
    /// <param name="graph">Control flow graph of the body.</param>
    /// <param name="inStates">In-states by block ordinal; null for a block never reached.</param>
    internal FixedPoint(ControlFlowGraph graph, TState?[] inStates)
    {
        this.graph = graph;
        this.inStates = inStates;
    }

    /// <summary>
    /// Replays each block once and shows the visitor every statement with the state before it.
    /// </summary>
    /// <param name="visitor">Visitor.</param>
    public void VisitStatements(IStatementVisitor<TState> visitor)
    {
        foreach (var block in graph.Blocks)
        {
            if (inStates[block.Ordinal] is not { } inState)
            {
                visitor.VisitUnreachedBlock(block);
                continue;
            }

            // One copy per block.
            var state = inState.Copy();
            var operations = block.Operations;
            for (var index = 0; index < operations.Length; index++)
            {
                visitor.VisitStatement(block, new IndexedStatement(index, operations[index]), state);
                state.Transfer(operations[index]);
            }

            if (block.BranchValue is { } branchValue)
            {
                visitor.VisitStatement(block, new IndexedStatement(operations.Length, branchValue), state);
            }
        }
    }
}
