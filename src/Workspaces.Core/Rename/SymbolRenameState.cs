// Copyright (c) .NET Foundation and Contributors. Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Roslynator.FindSymbols;
using Roslynator.Host.Mef;

namespace Roslynator.Rename;

internal class SymbolRenameState
{
    public SymbolRenameState(
        Solution solution,
        Func<ISymbol, bool> predicate,
        Func<ISymbol, string> getNewName,
        SymbolRenamerOptions? options = null,
        IProgress<SymbolRenameProgress>? progress = null)
    {
        Workspace = solution.Workspace;

        Predicate = predicate;
        GetNewName = getNewName;
        Progress = progress;
        Options = options ?? new SymbolRenamerOptions();
    }

    protected Workspace Workspace { get; }

    protected Solution CurrentSolution => Workspace.CurrentSolution;

    public SymbolRenamerOptions Options { get; }

    protected IProgress<SymbolRenameProgress>? Progress { get; }

    protected Func<ISymbol, string> GetNewName { get; }

    protected Func<ISymbol, bool> Predicate { get; }

    private bool DryRun => Options.DryRun;

    protected string? CurrentDirectoryPath { get; set; }

    public Task RenameSymbolsAsync(CancellationToken cancellationToken = default)
    {
        ImmutableArray<ProjectId> projectIds = CurrentSolution
            .GetProjectDependencyGraph()
            .GetTopologicallySortedProjects(cancellationToken)
            .ToImmutableArray();

        CurrentDirectoryPath = Path.GetDirectoryName(CurrentSolution.FilePath);

        return RenameSymbolsAsync(projectIds, isSolution: true, cancellationToken);
    }

    public Task RenameSymbolsAsync(
        IEnumerable<Project> projects,
        CancellationToken cancellationToken = default)
    {
        ImmutableArray<ProjectId> projectIds = CurrentSolution
            .GetProjectDependencyGraph()
            .GetTopologicallySortedProjects(cancellationToken)
            .Join(projects, id => id, p => p.Id, (id, _) => id)
            .ToImmutableArray();

        return RenameSymbolsAsync(projectIds, isSolution: false, cancellationToken);
    }

    protected virtual async Task RenameSymbolsAsync(
        ImmutableArray<ProjectId> projects,
        bool isSolution,
        CancellationToken cancellationToken = default)
    {
        foreach (RenameScope renameScope in GetRenameScopes())
        {
            for (int j = 0; j < projects.Length; j++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Project project = CurrentSolution.GetProject(projects[j])!;

                if (!isSolution)
                    CurrentDirectoryPath = Path.GetDirectoryName(project.FilePath);

                await AnalyzeProjectAsync(project, renameScope, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public virtual async Task RenameSymbolsAsync(
        Project project,
        CancellationToken cancellationToken = default)
    {
        CurrentDirectoryPath = Path.GetDirectoryName(project.FilePath);

        foreach (RenameScope renameScope in GetRenameScopes())
        {
            cancellationToken.ThrowIfCancellationRequested();

            await AnalyzeProjectAsync(project, renameScope, cancellationToken).ConfigureAwait(false);
        }
    }

    protected IEnumerable<RenameScope> GetRenameScopes()
    {
        if (!Options.SkipTypes)
            yield return RenameScope.Type;

        if (!Options.SkipMembers)
            yield return RenameScope.Member;

        if (!Options.SkipLocals)
            yield return RenameScope.Local;
    }

    protected async Task AnalyzeProjectAsync(
        Project project,
        RenameScope scope,
        CancellationToken cancellationToken = default)
    {
        project = CurrentSolution.GetProject(project.Id)!;

        IFindSymbolService? findSymbolService = MefWorkspaceServices.Default.GetService<IFindSymbolService>(project.Language);

        if (findSymbolService is null)
            throw new InvalidOperationException($"Language '{project.Language}' not supported.");

        ImmutableArray<string> previousIds = ImmutableArray<string>.Empty;
        ImmutableArray<string> previousPreviousIds = ImmutableArray<string>.Empty;

        var ignoreSymbolIds = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            var symbolProvider = new SymbolProvider()
            {
                IncludeGeneratedCode = Options.IncludeGeneratedCode,
                FileSystemMatcher = Options.FileSystemMatcher,
                RootDirectoryPath = CurrentDirectoryPath,
            };

            IEnumerable<ISymbol> symbols = await symbolProvider.GetSymbolsAsync(project, scope, cancellationToken).ConfigureAwait(false);

            if (scope == RenameScope.Type)
            {
                symbols = SymbolListHelpers.SortTypeSymbols(symbols);
            }
            else if (scope == RenameScope.Member)
            {
                symbols = SymbolListHelpers.SortAndFilterMemberSymbols(symbols);
            }
            else if (scope == RenameScope.Local)
            {
                await RenameLocalSymbolsAsync(symbols, findSymbolService, cancellationToken).ConfigureAwait(false);
                break;
            }
            else
            {
                throw new InvalidOperationException($"Unknown enum value '{scope}'.");
            }

            ImmutableArray<SymbolData>.Builder symbolDataBuilder = ImmutableArray.CreateBuilder<SymbolData>();

            foreach (ISymbol symbol in symbols)
            {
                Location location = symbol.Locations[0];
                SyntaxToken identifier = (await location.SourceTree!.GetRootAsync(cancellationToken).ConfigureAwait(false)).FindToken(location.SourceSpan.Start);
                var identifierPath = new IdentifierPath(identifier, project.GetDocumentId(location.SourceTree)!);
                ISymbol declaredSymbol = await identifierPath.FindDeclaredSymbolAsync(CurrentSolution, findSymbolService, cancellationToken).ConfigureAwait(false);
                string? symbolId = GetSymbolId(symbol);

                if (string.Equals(GetSymbolId(declaredSymbol), symbolId, StringComparison.Ordinal))
                    symbolDataBuilder.Add(new SymbolData(symbol, symbolId, identifierPath));
            }

            ImmutableArray<SymbolData> symbolData = symbolDataBuilder.ToImmutable();

            int length = symbolData.Length;

            if (length == 0)
                break;

            if (length == previousIds.Length
                && !symbolData.Select(f => f.Id).Except(previousIds, StringComparer.Ordinal).Any())
            {
                break;
            }

            if (length == previousPreviousIds.Length
                && !symbolData.Select(f => f.Id).Except(previousPreviousIds, StringComparer.Ordinal).Any())
            {
                break;
            }

            ImmutableArray<SymbolData> symbolData2 = symbolData
                .Where(f => (f.Id is null || !ignoreSymbolIds.Contains(f.Id))
                    && Predicate?.Invoke(f.Symbol) != false)
                .ToImmutableArray();

            List<string>? ignoredSymbolIds = await RenameSymbolsAsync(
                symbolData2,
                findSymbolService,
                cancellationToken)
                .ConfigureAwait(false);

            if (DryRun
                || scope == RenameScope.Local
                || symbolData2.Length == ignoredSymbolIds!.Count)
            {
                break;
            }

            foreach (string symbolId in ignoredSymbolIds!)
            {
                Debug.Assert(!ignoreSymbolIds.Contains(symbolId), symbolId);
                ignoreSymbolIds.Add(symbolId);
            }

            previousPreviousIds = previousIds;
            previousIds = symbolData.Select(f => f.Id).Where(f => f is not null).Cast<string>().ToImmutableArray();

            project = CurrentSolution.GetProject(project.Id)!;
        }
    }

    private async Task<List<string>?> RenameSymbolsAsync(
        IEnumerable<SymbolData> symbols,
        IFindSymbolService findSymbolService,
        CancellationToken cancellationToken)
    {
        List<string>? ignoredSymbolIds = null;

        if (!DryRun)
            ignoredSymbolIds = new List<string>();

        var remainingSymbols = new List<SymbolData>(symbols);

        while (remainingSymbols.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SymbolData symbolData = remainingSymbols[0];
            remainingSymbols.RemoveAt(0);

            Solution oldSolution = CurrentSolution;

            await RenameSymbolAsync(
                symbolData.IdentifierPath,
                symbolData.Id,
                findSymbolService,
                ignoredSymbolIds,
                cancellationToken)
                .ConfigureAwait(false);

            var changedDocumentIds = new HashSet<DocumentId>(CurrentSolution
                .GetChanges(oldSolution)
                .GetProjectChanges()
                .SelectMany(f => f.GetChangedDocuments()));

            foreach (SymbolData renamedCandidate in remainingSymbols
                .Prepend(symbolData)
                .Where(f => changedDocumentIds.Contains(f.IdentifierPath.DocumentId))
                .ToList())
            {
                SyntaxToken oldIdentifier = await renamedCandidate.IdentifierPath.FindIdentifierAsync(oldSolution, cancellationToken).ConfigureAwait(false);
                SyntaxToken newIdentifier = await renamedCandidate.IdentifierPath.FindIdentifierAsync(CurrentSolution, cancellationToken).ConfigureAwait(false);

                if (!string.Equals(oldIdentifier.Text, newIdentifier.Text, StringComparison.Ordinal))
                {
                    ISymbol renamedSymbol = await renamedCandidate.IdentifierPath.FindDeclaredSymbolAsync(CurrentSolution, findSymbolService, cancellationToken).ConfigureAwait(false);

                    IgnoreSymbol(renamedSymbol, ignoredSymbolIds);
                    remainingSymbols.RemoveAll(f => f.IdentifierPath == renamedCandidate.IdentifierPath);
                }
            }
        }

        return ignoredSymbolIds;
    }

    private async Task RenameLocalSymbolsAsync(
        IEnumerable<ISymbol> symbols,
        IFindSymbolService findSymbolService,
        CancellationToken cancellationToken)
    {
        foreach (IGrouping<SyntaxTree, SyntaxReference> grouping in symbols
            .Where(f => f.IsKind(SymbolKind.Event, SymbolKind.Field, SymbolKind.Method, SymbolKind.Property)
                && f.ContainingType.TypeKind != TypeKind.Enum)
            .Select(f => f.DeclaringSyntaxReferences[0])
            .OrderBy(f => f.SyntaxTree.FilePath)
            .GroupBy(f => f.SyntaxTree))
        {
            cancellationToken.ThrowIfCancellationRequested();

            Document document = CurrentSolution.GetDocument(grouping.Key)!;
            SemanticModel semanticModel = (await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false))!;

            foreach (SyntaxReference syntaxReference in grouping
                .OrderByDescending(f => f.Span.Start))
            {
                cancellationToken.ThrowIfCancellationRequested();

                SyntaxNode node = await syntaxReference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
                var nodePath = new SyntaxNodePath(node, document.Id);
                HashSet<int>? localFunctionIndexes = null;
                HashSet<int>? localSymbolIndexes = null;
                int i = 0;

                foreach (ISymbol symbol in findSymbolService.FindLocalSymbols(node, semanticModel, cancellationToken)
                    .OrderBy(f => f, LocalSymbolComparer.Instance))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (Predicate?.Invoke(symbol) != false)
                    {
                        if (symbol.Kind == SymbolKind.Method
                            || (symbol.IsKind(SymbolKind.Parameter, SymbolKind.TypeParameter)
                                && symbol.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction }))
                        {
                            (localFunctionIndexes ??= new HashSet<int>()).Add(i);
                        }
                        else
                        {
                            (localSymbolIndexes ??= new HashSet<int>()).Add(i);
                        }
                    }

                    i++;
                }

                if (localFunctionIndexes is not null)
                {
                    await RenameLocalSymbolsInNodeAsync(
                        nodePath,
                        localFunctionIndexes,
                        findSymbolService,
                        cancellationToken)
                        .ConfigureAwait(false);
                }

                if (localSymbolIndexes is not null)
                {
                    await RenameLocalSymbolsInNodeAsync(
                        nodePath,
                        localSymbolIndexes,
                        findSymbolService,
                        cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    private async Task RenameLocalSymbolsInNodeAsync(
        SyntaxNodePath nodePath,
        HashSet<int> indexes,
        IFindSymbolService findSymbolService,
        CancellationToken cancellationToken)
    {
        while (indexes.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SyntaxNode node = await nodePath.FindNodeAsync(CurrentSolution, cancellationToken).ConfigureAwait(false);
            Document document = CurrentSolution.GetDocument(node.SyntaxTree)!;
            SemanticModel semanticModel = (await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false))!;

            int i = 0;
            foreach (ISymbol symbol in findSymbolService.FindLocalSymbols(node, semanticModel, cancellationToken)
                .OrderBy(f => f, LocalSymbolComparer.Instance))
            {
                if (indexes.Remove(i))
                {
                    SyntaxToken identifier = node.FindToken(symbol.Locations[0].SourceSpan.Start);

                    await RenameSymbolAsync(
                        new IdentifierPath(identifier, document.Id),
                        GetSymbolId(symbol),
                        findSymbolService,
                        ignoreIds: null,
                        cancellationToken)
                        .ConfigureAwait(false);

                    break;
                }

                i++;
            }
        }
    }

    private async Task RenameSymbolAsync(
        IdentifierPath identifierPath,
        string? symbolId,
        IFindSymbolService findSymbolService,
        List<string>? ignoreIds,
        CancellationToken cancellationToken)
    {
        SyntaxToken identifier = await identifierPath.FindIdentifierAsync(CurrentSolution, cancellationToken).ConfigureAwait(false);
        Document document = CurrentSolution.GetDocument(identifier.SyntaxTree)!;
        ISymbol symbol = await identifierPath.FindDeclaredSymbolAsync(CurrentSolution, findSymbolService, cancellationToken).ConfigureAwait(false);

        SymbolRenameOutcome outcome = await RenameSymbolAsync(symbol, symbolId, ignoreIds, findSymbolService, identifier.Span, document, cancellationToken).ConfigureAwait(false);

        if (outcome is SymbolSkipped)
            return;

        if (outcome is not SolutionRenamed renamed)
            throw new InvalidOperationException($"Unknown rename outcome '{outcome.GetType().Name}'.");

#if DEBUG
        IEnumerable<ReferencedSymbol> referencedSymbols = await Microsoft.CodeAnalysis.FindSymbols.SymbolFinder.FindReferencesAsync(
            symbol,
            document.Project.Solution,
            cancellationToken)
            .ConfigureAwait(false);

        Solution oldSolution = CurrentSolution;
#endif
        if (!Workspace.TryApplyChanges(renamed.Solution))
            throw new InvalidOperationException($"Cannot apply changes to a solution when renaming symbol '{symbol.ToDisplayString(SymbolDisplayFormats.FullName)}'.");
#if DEBUG
        SyntaxToken newIdentifier = await identifierPath.FindIdentifierAsync(CurrentSolution, cancellationToken).ConfigureAwait(false);
        int diff = newIdentifier.Text.Length - identifier.Text.Length;
        HashSet<Location> locations = await GetLocationsAsync(referencedSymbols, symbol).ConfigureAwait(false);

        Debug.Assert(string.Equals(renamed.NewName, newIdentifier.ValueText, StringComparison.Ordinal), $"{renamed.NewName}\n{newIdentifier.ValueText}");

        foreach (IGrouping<DocumentId, Location> grouping in locations
            .GroupBy(f => renamed.Solution.GetDocument(oldSolution.GetDocumentId(f.SourceTree))!.Id))
        {
            DocumentId documentId = grouping.Key;
            Document newDocument = renamed.Solution.GetDocument(documentId)!;
            int offset = 0;

            foreach (TextSpan span2 in grouping
                .Select(f => f.SourceSpan)
                .OrderBy(f => f.Start))
            {
                var s = new TextSpan(span2.Start + offset, span2.Length + diff);
                SyntaxNode r = (await newDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false))!;
                SyntaxToken t = r.FindToken(s.Start, findInsideTrivia: true);

                // C# string literal token (inside SuppressMessageAttribute)
                if (t.RawKind == 8511)
                {
                    string text = t.ValueText.Substring(s.Start - t.SpanStart, renamed.NewName.Length);

                    Debug.Assert(string.Equals(renamed.NewName, text, StringComparison.Ordinal), text);
                }
                else
                {
                    Debug.Assert(findSymbolService.CanBeRenamed(t));
                    Debug.Assert(t.Span == s);
                }

                offset += diff;
            }
        }

        async Task<HashSet<Location>> GetLocationsAsync(IEnumerable<ReferencedSymbol> referencedSymbols, ISymbol? symbol = null)
        {
            var locations = new HashSet<Location>();

            foreach (Location location in GetLocations())
            {
                TextSpan span = location.SourceSpan;

                if (symbol is not null)
                {
                    // 'this' and 'base' constructor references
                    if (symbol.Name.Length == 4
                        || symbol.Name.Length != span.Length)
                    {
                        SyntaxNode root = await location.SourceTree!.GetRootAsync(cancellationToken).ConfigureAwait(false);
                        SyntaxToken token = root.FindToken(span.Start, findInsideTrivia: true);

                        Debug.Assert(token.Span == span);

                        if (token.Span == span
                            && !findSymbolService.CanBeRenamed(token))
                        {
                            continue;
                        }
                    }
                }

                locations.Add(location);
            }

            return locations;

            IEnumerable<Location> GetLocations()
            {
                foreach (ReferencedSymbol referencedSymbol in referencedSymbols)
                {
                    if (referencedSymbol.Definition is not IMethodSymbol methodSymbol
                        || !methodSymbol.MethodKind.Is(MethodKind.PropertyGet, MethodKind.PropertySet, MethodKind.EventAdd, MethodKind.EventRemove))
                    {
                        foreach (Location location in referencedSymbol.Definition.Locations)
                            yield return location;
                    }

                    foreach (ReferenceLocation referenceLocation in referencedSymbol.Locations)
                    {
                        if (!referenceLocation.IsImplicit && !referenceLocation.IsCandidateLocation)
                            yield return referenceLocation.Location;
                    }
                }
            }
        }
#endif
    }

    protected virtual async Task<SymbolRenameOutcome> RenameSymbolAsync(
        ISymbol symbol,
        string? symbolId,
        List<string>? ignoreIds,
        IFindSymbolService findSymbolService,
        TextSpan span,
        Document document,
        CancellationToken cancellationToken)
    {
        Solution newSolution;
        string newName = GetNewName(symbol);

        if (!findSymbolService.SyntaxFacts.IsValidIdentifier(newName))
            throw new InvalidOperationException($"'{newName}' is not valid identifier. Cannot rename symbol '{symbol.ToDisplayString(SymbolDisplayFormats.FullName)}'.");

        if (DryRun)
        {
            Report(symbol, newName, SymbolRenameResult.Success);
            return new SymbolSkipped();
        }

        try
        {
#if ROSLYN_4_4
            var options = new Microsoft.CodeAnalysis.Rename.SymbolRenameOptions(
                RenameOverloads: Options.RenameOverloads,
                RenameInStrings: Options.RenameInStrings,
                RenameInComments: Options.RenameInComments,
                RenameFile: Options.RenameFile);

            newSolution = await Microsoft.CodeAnalysis.Rename.Renamer.RenameSymbolAsync(
                CurrentSolution,
                symbol,
                options,
                newName,
                cancellationToken)
                .ConfigureAwait(false);
#else
            newSolution = await Microsoft.CodeAnalysis.Rename.Renamer.RenameSymbolAsync(
                CurrentSolution,
                symbol,
                newName,
                default(Microsoft.CodeAnalysis.Options.OptionSet)!,
                cancellationToken)
                .ConfigureAwait(false);
#endif
        }
        catch (InvalidOperationException ex)
        {
            Report(symbol, newName, SymbolRenameResult.Error, ex);

            IgnoreSymbolId(symbolId, ignoreIds);
            return new SymbolSkipped();
        }

        CompilationErrorResolution resolution = Options.CompilationErrorResolution;

        if (resolution != CompilationErrorResolution.Ignore)
        {
            Project newProject = newSolution.GetDocument(document.Id)!.Project;
            Compilation compilation = (await newProject.GetCompilationAsync(cancellationToken).ConfigureAwait(false))!;

            foreach (Diagnostic diagnostic in compilation.GetDiagnostics(cancellationToken))
            {
                if (!Options.IgnoredCompilerDiagnosticIds.Contains(diagnostic.Id))
                {
                    Report(symbol, newName, SymbolRenameResult.CompilationError);

                    if (resolution == CompilationErrorResolution.Skip)
                    {
                        IgnoreSymbolId(symbolId, ignoreIds);
                        return new SymbolSkipped();
                    }
                    else if (resolution == CompilationErrorResolution.Throw)
                    {
                        throw new InvalidOperationException("Renaming of a symbol causes compiler diagnostics.");
                    }
                    else
                    {
                        throw new InvalidOperationException($"Unknown enum value '{resolution}'.");
                    }
                }
            }
        }

        Report(symbol, newName, SymbolRenameResult.Success);

        return new SolutionRenamed(newName, newSolution);
    }

    private void Report(
        ISymbol symbol,
        string newName,
        SymbolRenameResult result,
        Exception? exception = null)
    {
        Progress?.Report(new SymbolRenameProgress(symbol, newName, result, exception));
    }

    private static string? GetSymbolId(ISymbol symbol)
    {
        string id;

        switch (symbol.Kind)
        {
            case SymbolKind.Local:
            {
                return null;
            }
            case SymbolKind.Method:
            {
                var methodSymbol = (IMethodSymbol)symbol;

                if (methodSymbol.MethodKind == MethodKind.LocalFunction)
                {
                    id = symbol.Name;
                    ISymbol cs = symbol.ContainingSymbol;

                    while (cs is IMethodSymbol { MethodKind: MethodKind.LocalFunction })
                    {
                        id = cs.Name + "." + id;
                        cs = cs.ContainingSymbol;
                    }

                    return id;
                }

                break;
            }
            case SymbolKind.Parameter:
            case SymbolKind.TypeParameter:
            {
                ISymbol cs = symbol.ContainingSymbol;

                if (cs is IMethodSymbol methodSymbol)
                {
                    if (methodSymbol.MethodKind == MethodKind.AnonymousFunction)
                        return null;

                    if (methodSymbol.MethodKind == MethodKind.LocalFunction)
                    {
                        id = cs.Name + " " + symbol.Name;
                        cs = cs.ContainingSymbol;

                        while (cs is IMethodSymbol { MethodKind: MethodKind.LocalFunction })
                        {
                            id = cs.Name + "." + id;
                            cs = cs.ContainingSymbol;
                        }

                        return id;
                    }
                }

                return symbol.ContainingSymbol.GetDocumentationCommentId() + " " + (symbol.GetDocumentationCommentId() ?? symbol.Name);
            }
        }

        return symbol.GetDocumentationCommentId();
    }

    private static void IgnoreSymbol(ISymbol symbol, List<string>? ignoreIds)
    {
        if (ignoreIds is not null)
        {
            string? id = GetSymbolId(symbol);

            if (id is not null)
                ignoreIds.Add(id);
        }
    }

    private static void IgnoreSymbolId(string? symbolId, List<string>? ignoreIds)
    {
        if (symbolId is not null
            && ignoreIds is not null)
        {
            ignoreIds.Add(symbolId);
        }
    }
}
