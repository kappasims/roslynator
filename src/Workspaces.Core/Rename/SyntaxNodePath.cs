// Copyright (c) .NET Foundation and Contributors. Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;

namespace Roslynator.Rename;

internal class SyntaxNodePath
{
    private readonly ImmutableArray<int> _childIndexes;
    private readonly int _rawKind;

    public SyntaxNodePath(SyntaxNode node, DocumentId documentId)
    {
        ImmutableArray<int>.Builder childIndexes = ImmutableArray.CreateBuilder<int>();
        SyntaxNode current = node;

        while (current.Parent is not null)
        {
            childIndexes.Add(GetChildIndex(current.Parent, current));
            current = current.Parent;
        }

        childIndexes.Reverse();

        DocumentId = documentId;
        _childIndexes = childIndexes.ToImmutable();
        _rawKind = node.RawKind;
    }

    public DocumentId DocumentId { get; }

    public async Task<SyntaxNode> FindNodeAsync(Solution solution, CancellationToken cancellationToken)
    {
        Document document = solution.GetDocument(DocumentId)!;
        SyntaxNode node = (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;

        foreach (int index in _childIndexes)
        {
            ChildSyntaxList children = node.ChildNodesAndTokens();

            if (index >= children.Count
                || children[index].AsNode() is not SyntaxNode child)
            {
                throw new InvalidOperationException($"Cannot find the node at its recorded position in '{document.Name}'.");
            }

            node = child;
        }

        if (node.RawKind != _rawKind)
            throw new InvalidOperationException($"The node at the recorded position in '{document.Name}' is of a different kind.");

        return node;
    }

    public static int GetChildIndex(SyntaxNode parent, SyntaxNodeOrToken child)
    {
        int index = 0;

        foreach (SyntaxNodeOrToken nodeOrToken in parent.ChildNodesAndTokens())
        {
            if (nodeOrToken == child)
                return index;

            index++;
        }

        throw new InvalidOperationException("The node is not a child of its parent.");
    }
}
