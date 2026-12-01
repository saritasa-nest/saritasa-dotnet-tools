# Forward pass

The forward pass reads a method body in the order the code runs. While it reads, it collects facts about the
code above, for example which navigations are loaded. These facts are the state. Before each statement, the
analyzer gets the state and can check the statement with it.

## How it works

The body is split into blocks of statements (Roslyn's control flow graph). The pass goes over the blocks twice.

**Pass 1: find the fixed point.**

The goal is the in-state of every block. We run blocks and pass their results to the next blocks, until nothing
changes any more. This final result is the fixed point.

The in-state is what we know when the block starts. If several blocks lead to it, it joins what comes from all
of them.

1. Give the first block the start state and put it on the worklist: the list of blocks to run.
2. Take the block with the lowest number from the worklist.
3. **Transfer:** copy its in-state and apply its statements to the copy. This gives the out-state.
4. **Join:** add the out-state to the in-state of each next block. If that in-state changed, put the block on the
   worklist.
5. Repeat from step 2 until the worklist is empty.

The lowest number is almost the source order, so most blocks run only once. Loops are the exception: the first
run of a loop start knows only the state from before the loop. Later, the end of the loop body adds its state,
and the block runs again.

**Pass 2: visit statements.** Each block runs exactly once, with its final in-state, and the analyzer sees
every statement with the state before it. This pass works on a copy, so the saved in-states do not change.
If we reported in pass 1, we would see some statements twice, the first time with a state that is not complete.

## Limits for now

- **Catch and finally blocks are reported as not reached:** the graph has no edges to them yet.
- **No limit on how often a block runs:** a join that always changes would loop forever. We may add a limit
  later.
