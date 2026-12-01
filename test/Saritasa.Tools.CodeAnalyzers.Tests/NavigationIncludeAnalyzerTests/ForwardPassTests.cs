using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Saritasa.Tools.CodeAnalyzers.Analyzers.NavigationInclude.Forward;
using Xunit;

namespace Saritasa.Tools.CodeAnalyzers.Tests.NavigationIncludeAnalyzerTests;

/// <summary>
/// Tests for <see cref="ForwardPass"/> on its own. The state is the set of <c>Mark("label")</c> calls that may have
/// run before a point; each test asks what that set is before one of the marks.
/// </summary>
public class ForwardPassTests
{
    /// <summary>
    /// In straight code a mark sees every mark above it.
    /// </summary>
    [Fact]
    public void FindFixedPoint_StraightLine_SeesMarksAbove()
    {
        var marks = Run(
            """
            Mark("a");
            Mark("b");
            """);

        Assert.Equal("a", marks.Before["b"]);
    }

    /// <summary>
    /// Where two branches meet, the marks of both are seen.
    /// </summary>
    [Fact]
    public void FindFixedPoint_IfElse_JoinSeesBothBranches()
    {
        var marks = Run(
            """
            if (flag)
            {
                Mark("then");
            }
            else
            {
                Mark("else");
            }

            Mark("join");
            """);

        Assert.Equal("else, then", marks.Before["join"]);
    }

    /// <summary>
    /// The start of a loop body sees the end of the body, from the round before.
    /// </summary>
    [Fact]
    public void FindFixedPoint_Loop_StartSeesEndOfBody()
    {
        var marks = Run(
            """
            Mark("before");
            while (flag)
            {
                Mark("start");
                Mark("end");
            }
            """);

        Assert.Equal("before, end, start", marks.Before["start"]);
    }

    /// <summary>
    /// Code after a return is never reached.
    /// </summary>
    [Fact]
    public void FindFixedPoint_CodeAfterReturn_IsUnreached()
    {
        var marks = Run(
            """
            return;
            Mark("dead");
            """);

        Assert.Contains("dead", marks.Unreached);
    }

    private static MarkRecorder Run(string body)
    {
        var source =
            $$"""
            class Snippet
            {
                void Method(bool flag)
                {
            {{body}}
                }

                static void Mark(string label)
                {
                }
            }
            """;

        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "Snippet",
            [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().First();
        var graph = ControlFlowGraph.Create((IMethodBodyOperation)compilation.GetSemanticModel(tree).GetOperation(method));

        var marks = new MarkRecorder();
        ForwardPass
            .FindFixedPoint(graph, new MarkState(), CancellationToken.None)
            .VisitStatements(marks);
        return marks;
    }

    private static string GetMarkMethodArgument(IOperation statement)
        => statement is IExpressionStatementOperation { Operation: IInvocationOperation { TargetMethod.Name: "Mark" } call }
            ? call.Arguments[0].Value.ConstantValue.Value as string
            : null;

    /// <summary>
    /// The labels of the <c>Mark</c> calls that may have run before a point.
    /// </summary>
    private sealed class MarkState : IForwardPassState<MarkState>
    {
        public SortedSet<string> Labels { get; } = [];

        public MarkState Copy()
        {
            var copy = new MarkState();
            copy.Labels.UnionWith(Labels);
            return copy;
        }

        public void Transfer(IOperation statement)
        {
            if (GetMarkMethodArgument(statement) is { } label)
            {
                Labels.Add(label);
            }
        }

        public JoinResult Join(MarkState incoming)
        {
            var countBefore = Labels.Count;
            Labels.UnionWith(incoming.Labels);
            return Labels.Count == countBefore ? JoinResult.Unchanged : JoinResult.Changed;
        }
    }

    /// <summary>
    /// Writes down the state before every mark, and the marks the pass never reached.
    /// </summary>
    private sealed class MarkRecorder : IStatementVisitor<MarkState>
    {
        public Dictionary<string, string> Before { get; } = [];

        public List<string> Unreached { get; } = [];

        public void VisitStatement(BasicBlock block, in IndexedStatement statement, MarkState stateBefore)
        {
            if (GetMarkMethodArgument(statement.Operation) is { } label)
            {
                Before[label] = string.Join(", ", stateBefore.Labels);
            }
        }

        public void VisitUnreachedBlock(BasicBlock block)
            => Unreached.AddRange(block.Operations.Select(GetMarkMethodArgument).OfType<string>());
    }
}
