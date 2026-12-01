using Microsoft.CodeAnalysis.FlowAnalysis;

namespace Saritasa.Tools.CodeAnalyzers.Analyzers.NavigationInclude.Forward;

/// <summary>
/// Runs a state forward through a body.
/// </summary>
internal static class ForwardPass
{
    /// <summary>
    /// Runs the worklist until no in-state changes.
    /// </summary>
    /// <remarks>
    /// The textbook worklist algorithm of dataflow analysis: a block's in-state goes through the transfer function
    /// to its out-state, which is joined into the in-state of every successor.
    /// </remarks>
    /// <typeparam name="TState">State the pass computes.</typeparam>
    /// <param name="graph">Control flow graph of the body.</param>
    /// <param name="entryState">State when the body starts.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>In-state of every reached block.</returns>
    public static FixedPoint<TState> FindFixedPoint<TState>(
        ControlFlowGraph graph,
        TState entryState,
        CancellationToken cancellationToken)
        where TState : class, IForwardPassState<TState>
    {
        var blocks = graph.Blocks;

        // By block ordinal; null until a state arrives at the block.
        var inStates = new TState?[blocks.Length];

        // By block ordinal; true while the block is on the worklist: its in-state changed and it has to run again.
        var worklist = new bool[blocks.Length];

        // Block 0 is Roslyn's empty entry block. A copy, so the caller's state stays its own.
        inStates[0] = entryState.Copy();
        worklist[0] = true;

        const int worklistEmpty = -1;
        var ordinal = 0;
        while (ordinal != worklistEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();

            worklist[ordinal] = false;
            var block = blocks[ordinal];

            var outState = Transfer(block, inStates[ordinal]
                ?? throw new InvalidOperationException("A block on the worklist always has an in-state."));

            // The first state to arrive is copied; later ones are joined, and only a change puts the successor on
            // the worklist.
            foreach (var successor in GetSuccessors(block))
            {
                var successorInState = inStates[successor.Ordinal];
                if (successorInState is null)
                {
                    inStates[successor.Ordinal] = outState.Copy();
                    worklist[successor.Ordinal] = true;
                }
                else
                {
                    var joinResult = successorInState.Join(outState);
                    if (joinResult == JoinResult.Changed)
                    {
                        worklist[successor.Ordinal] = true;
                    }
                }
            }

            // The lowest ordinal runs next: mostly source order, so most blocks run once.
            ordinal = Array.IndexOf(worklist, true);
        }

        return new FixedPoint<TState>(graph, inStates);
    }

    /// <summary>
    /// The transfer function: returns a copy of the in-state with the block's statements applied, the branch value
    /// last.
    /// </summary>
    private static TState Transfer<TState>(BasicBlock block, TState inState)
        where TState : class, IForwardPassState<TState>
    {
        var state = inState.Copy();
        foreach (var statement in block.Operations)
        {
            state.Transfer(statement);
        }

        if (block.BranchValue is { } branchValue)
        {
            state.Transfer(branchValue);
        }

        return state;
    }

    /// <summary>
    /// Returns the blocks control goes to next; none for a throw.
    /// </summary>
    private static IEnumerable<BasicBlock> GetSuccessors(BasicBlock block)
    {
        if (block.FallThroughSuccessor?.Destination is { } fallThrough)
        {
            yield return fallThrough;
        }

        if (block.ConditionalSuccessor?.Destination is { } conditional)
        {
            yield return conditional;
        }
    }
}
