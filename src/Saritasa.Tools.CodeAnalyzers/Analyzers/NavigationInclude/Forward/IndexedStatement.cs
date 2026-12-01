using Microsoft.CodeAnalysis;

namespace Saritasa.Tools.CodeAnalyzers.Analyzers.NavigationInclude.Forward;

/// <summary>
/// A statement and its position in its block.
/// </summary>
internal readonly struct IndexedStatement
{
    /// <summary>
    /// Initializes the statement.
    /// </summary>
    /// <param name="index">Position in the block.</param>
    /// <param name="operation">Statement or branch value.</param>
    public IndexedStatement(int index, IOperation operation)
    {
        Index = index;
        Operation = operation;
    }

    /// <summary>
    /// Position in the block; the branch value comes last.
    /// </summary>
    public int Index { get; }

    /// <summary>
    /// Statement or branch value.
    /// </summary>
    public IOperation Operation { get; }
}
