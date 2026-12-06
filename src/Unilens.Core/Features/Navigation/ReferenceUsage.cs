using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Unilens.Features.Navigation;

/// <summary>How a reference uses its symbol, read from the syntax around it.</summary>
public enum ReferenceUsage
{
    /// <summary>A read, a call or any other use.</summary>
    Read,

    /// <summary>
    /// The target of an assignment (simple or compound, in an object initializer or a deconstruction), of <c>++</c> or
    /// <c>--</c>, or a <c>ref</c> or <c>out</c> argument.
    /// </summary>
    Write,

    /// <summary><c>event += handler</c>.</summary>
    Subscribe,

    /// <summary><c>event -= handler</c>.</summary>
    Unsubscribe,

    /// <summary>The type of a <c>new T(…)</c> expression, or the <c>new</c> of a target-typed <c>new(…)</c>.</summary>
    Creation,

    /// <summary>A <c>cref</c> in a documentation comment.</summary>
    Documentation,
}

/// <summary>Classifies a reference by the syntax around its name.</summary>
public static class ReferenceUsageClassifier
{
    /// <summary>The usage of the name at <paramref name="span"/> in <paramref name="root"/>.</summary>
    /// <param name="root">The syntax root of the reference's document.</param>
    /// <param name="span">The span of the referencing name.</param>
    /// <param name="isEvent">Whether the referenced symbol is an event, so <c>+=</c> and <c>-=</c> mean (un)subscribing.</param>
    public static ReferenceUsage Classify(SyntaxNode root, TextSpan span, bool isEvent)
    {
        SyntaxNode node = root.FindNode(span, findInsideTrivia: true, getInnermostNodeForTie: true);
        if (node.IsPartOfStructuredTrivia())
        {
            return ReferenceUsage.Documentation;
        }

        if (node is ImplicitObjectCreationExpressionSyntax)
        {
            return ReferenceUsage.Creation;
        }

        SyntaxNode expression = node;
        while (expression.Parent is { } parent
            && (parent is MemberAccessExpressionSyntax access && access.Name == expression
                || parent is QualifiedNameSyntax qualified && qualified.Right == expression
                || parent is AliasQualifiedNameSyntax alias && alias.Name == expression
                || parent is ParenthesizedExpressionSyntax
                || parent is GenericNameSyntax
                || parent is MemberBindingExpressionSyntax))
        {
            expression = parent;
        }

        // a?.b: the member binding is the "when not null" part of a conditional access; a write targets the whole access.
        while (expression.Parent is ConditionalAccessExpressionSyntax conditional && conditional.WhenNotNull == expression)
        {
            expression = conditional;
        }

        switch (expression.Parent)
        {
            case AssignmentExpressionSyntax assignment when assignment.Left == expression:
                return assignment.Kind() switch
                {
                    SyntaxKind.AddAssignmentExpression when isEvent => ReferenceUsage.Subscribe,
                    SyntaxKind.SubtractAssignmentExpression when isEvent => ReferenceUsage.Unsubscribe,
                    _ => ReferenceUsage.Write,
                };
            case PrefixUnaryExpressionSyntax prefix when prefix.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression:
                return ReferenceUsage.Write;
            case PostfixUnaryExpressionSyntax postfix when postfix.Kind() is SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression:
                return ReferenceUsage.Write;
            case ArgumentSyntax argument when argument.RefKindKeyword.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword:
                return ReferenceUsage.Write;
            case ArgumentSyntax { Parent: TupleExpressionSyntax tuple } when IsDeconstructionTarget(tuple):
                return ReferenceUsage.Write;
            case RefExpressionSyntax:
                return ReferenceUsage.Write;
            case ObjectCreationExpressionSyntax creation when creation.Type == expression:
                return ReferenceUsage.Creation;
            default:
                return ReferenceUsage.Read;
        }
    }

    /// <summary>
    /// Whether the reference at <paramref name="span"/> is the <c>new</c> of a target-typed <c>new(…)</c>, which Roslyn
    /// reports as an implicit reference to the constructor it calls.
    /// </summary>
    public static bool IsImplicitCreation(SyntaxNode root, TextSpan span) =>
        root.FindNode(span, getInnermostNodeForTie: true) is ImplicitObjectCreationExpressionSyntax;

    private static bool IsDeconstructionTarget(TupleExpressionSyntax tuple)
    {
        SyntaxNode current = tuple;
        while (current.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax outer })
        {
            current = outer;
        }

        return current.Parent is AssignmentExpressionSyntax assignment && assignment.Left == current;
    }
}
