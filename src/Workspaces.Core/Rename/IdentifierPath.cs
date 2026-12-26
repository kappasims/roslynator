// Copyright (c) .NET Foundation and Contributors. Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Roslynator.FindSymbols;

namespace Roslynator.Rename;

internal class IdentifierPath
{
    private readonly SyntaxNodePath _parentPath;
    private readonly int _tokenIndex;

    public IdentifierPath(SyntaxToken identifier, DocumentId documentId)
    {
        SyntaxNode parent = identifier.Parent!;

        _parentPath = new SyntaxNodePath(parent, documentId);
        _tokenIndex = SyntaxNodePath.GetChildIndex(parent, identifier);
    }

    public DocumentId DocumentId
    {
        get { return _parentPath.DocumentId; }
    }

    public async Task<SyntaxToken> FindIdentifierAsync(Solution solution, CancellationToken cancellationToken)
    {
        SyntaxNode parent = await _parentPath.FindNodeAsync(solution, cancellationToken).ConfigureAwait(false);

        return parent.ChildNodesAndTokens()[_tokenIndex].AsToken();
    }

    public async Task<ISymbol> FindDeclaredSymbolAsync(
        Solution solution,
        IFindSymbolService findSymbolService,
        CancellationToken cancellationToken)
    {
        SyntaxToken identifier = await FindIdentifierAsync(solution, cancellationToken).ConfigureAwait(false);

        SyntaxNode node = findSymbolService.FindDeclaration(identifier.Parent!)
            ?? throw new InvalidOperationException($"Cannot find the declaration of '{identifier.ValueText}'.");

        SemanticModel semanticModel = (await solution.GetDocument(identifier.SyntaxTree)!.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false))!;

        return semanticModel.GetDeclaredSymbol(node, cancellationToken)
            ?? semanticModel.GetSymbol(node, cancellationToken)
            ?? throw new InvalidOperationException($"Cannot find the symbol declared by '{identifier.ValueText}'.");
    }
}
