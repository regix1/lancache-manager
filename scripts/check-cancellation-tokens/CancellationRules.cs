// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace CheckCancellationTokens;

internal static class CancellationRules
{
    internal static List<Violation> EvaluateCompilation(
        Compilation compilation,
        string repoRoot,
        IReadOnlySet<MemberRuleKey> allowlist,
        bool includeAllTrees,
        CancellationToken cancellationToken)
    {
        var symbols = new KnownSymbols(compilation);
        if (symbols.CancellationToken is null)
        {
            return [];
        }

        var disposedFieldCache = new Dictionary<IFieldSymbol, bool>(SymbolEqualityComparer.Default);
        var violations = new List<Violation>();

        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            if (string.IsNullOrEmpty(tree.FilePath))
            {
                continue;
            }

            string relativePath = ToRelativePath(tree.FilePath, repoRoot);
            if (!includeAllTrees && !IsCheckedProjectSourcePath(relativePath))
            {
                continue;
            }

            SyntaxNode root = tree.GetRoot(cancellationToken);
            string treeSource = root.ToString();
            bool hasAliasUsing = root is CompilationUnitSyntax unit
                && unit.Usings.Any(u => u.Alias is not null);
            SemanticModel semanticModel = compilation.GetSemanticModel(tree);

            CheckCT01(root, semanticModel, symbols, hasAliasUsing, relativePath, violations, cancellationToken);
            CheckCT04NonLastToken(root, semanticModel, symbols, hasAliasUsing, relativePath, violations, cancellationToken);
            CheckCT05(root, treeSource, semanticModel, symbols, allowlist, relativePath, violations, cancellationToken);
            if (treeSource.Contains("None", StringComparison.Ordinal))
            {
                CheckCT06(root, semanticModel, symbols, relativePath, violations, cancellationToken);
            }

            CheckCT07(root, semanticModel, symbols, hasAliasUsing, relativePath, violations, cancellationToken);
            CheckCT08(root, semanticModel, compilation, symbols, hasAliasUsing, disposedFieldCache, relativePath, violations, cancellationToken);
            if (treeSource.Contains("catch", StringComparison.Ordinal))
            {
                CheckCT09(root, semanticModel, symbols, relativePath, violations, cancellationToken);
            }

            if (treeSource.Contains("WaitAsync", StringComparison.Ordinal))
            {
                HashSet<int> commentLines = CollectCommentLines(root);
                CheckCT10(root, semanticModel, symbols, commentLines, relativePath, violations, cancellationToken);
            }

            if (treeSource.Contains("CancelAfter", StringComparison.Ordinal))
            {
                CheckCT11(root, semanticModel, symbols, relativePath, violations, cancellationToken);
            }
        }

        return violations;
    }

    internal static List<Violation> DeduplicateAndFilter(
        IEnumerable<Violation> rawViolations,
        IReadOnlySet<MemberRuleKey> allowlist)
    {
        var seen = new HashSet<(string RuleId, string RelativePath, int Line, int Column)>();
        var result = new List<Violation>();

        foreach (Violation violation in rawViolations)
        {
            if (!seen.Add((violation.RuleId, violation.RelativePath, violation.Line, violation.Column)))
            {
                continue;
            }

            if (!violation.BypassAllowlist
                && allowlist.Contains(new MemberRuleKey(violation.RuleId, violation.RelativePath, violation.Member)))
            {
                continue;
            }

            result.Add(violation);
        }

        result.Sort((left, right) =>
        {
            int cmp = StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = left.Line.CompareTo(right.Line);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = left.Column.CompareTo(right.Column);
            if (cmp != 0)
            {
                return cmp;
            }

            return StringComparer.Ordinal.Compare(left.RuleId, right.RuleId);
        });

        return result;
    }

    internal static bool IsCheckedProjectSourcePath(string relativePath)
    {
        bool matchesProject = false;
        foreach ((string folder, _, _) in Program.RequiredProjects)
        {
            if (relativePath.StartsWith(folder + "/", StringComparison.Ordinal))
            {
                matchesProject = true;
                break;
            }
        }

        if (!matchesProject)
        {
            return false;
        }

        return !relativePath.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            && !relativePath.Contains("/bin/", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ToRelativePath(string filePath, string repoRoot)
    {
        if (Path.IsPathRooted(filePath))
        {
            string fullRepo = Path.GetFullPath(repoRoot);
            string fullFile = Path.GetFullPath(filePath);
            return Path.GetRelativePath(fullRepo, fullFile).Replace('\\', '/');
        }

        return filePath.Replace('\\', '/');
    }

    internal static string GetMemberKey(SyntaxNode node)
    {
        string? memberName = null;
        var typeNames = new List<string>();

        for (SyntaxNode? current = node; current is not null; current = current.Parent)
        {
            if (memberName is null)
            {
                switch (current)
                {
                    case MethodDeclarationSyntax method:
                        memberName = method.Identifier.ValueText;
                        break;
                    case ConstructorDeclarationSyntax ctor:
                        memberName = ctor.Identifier.ValueText;
                        break;
                    case DestructorDeclarationSyntax dtor:
                        memberName = "~" + dtor.Identifier.ValueText;
                        break;
                    case PropertyDeclarationSyntax prop:
                        memberName = prop.Identifier.ValueText;
                        break;
                    case IndexerDeclarationSyntax:
                        memberName = "this";
                        break;
                    case EventDeclarationSyntax ev:
                        memberName = ev.Identifier.ValueText;
                        break;
                    case OperatorDeclarationSyntax:
                    case ConversionOperatorDeclarationSyntax:
                        memberName = "operator";
                        break;
                    case DelegateDeclarationSyntax del:
                        memberName = del.Identifier.ValueText;
                        break;
                    case FieldDeclarationSyntax field:
                        VariableDeclaratorSyntax? declarator = node.AncestorsAndSelf().OfType<VariableDeclaratorSyntax>().FirstOrDefault();
                        memberName = declarator is not null
                            ? declarator.Identifier.ValueText
                            : field.Declaration.Variables[0].Identifier.ValueText;
                        break;
                    case TypeDeclarationSyntax primaryCtorType when primaryCtorType.ParameterList is not null:
                        memberName = primaryCtorType.Identifier.ValueText;
                        break;
                }
            }

            if (current is BaseTypeDeclarationSyntax typeDecl)
            {
                typeNames.Add(typeDecl.Identifier.ValueText);
            }
        }

        if (typeNames.Count == 0)
        {
            return memberName is not null ? memberName + ".Invoke" : "Program.Main";
        }

        typeNames.Reverse();
        string fullTypeName = string.Join('.', typeNames);
        return memberName is not null ? fullTypeName + "." + memberName : fullTypeName + ".Type";
    }

    private static void CheckCT01(
        SyntaxNode root,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        bool hasAliasUsing,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        foreach (ParameterSyntax parameter in root.DescendantNodes().OfType<ParameterSyntax>())
        {
            string syntaxParamName = parameter.Identifier.ValueText;
            if (syntaxParamName == "cancellationToken" || syntaxParamName == "_")
            {
                continue;
            }

            if (!hasAliasUsing
                && parameter.Type is not null
                && !parameter.Type.ToString().Contains("CancellationToken", StringComparison.Ordinal))
            {
                continue;
            }

            IParameterSymbol? paramSymbol = semanticModel.GetDeclaredSymbol(parameter, cancellationToken);
            if (paramSymbol is null || !SymbolEqualityComparer.Default.Equals(paramSymbol.Type, symbols.CancellationToken))
            {
                continue;
            }

            string paramName = paramSymbol.Name;
            if (paramName == "cancellationToken" || paramName == "_" || paramSymbol.IsDiscard)
            {
                continue;
            }

            if (paramSymbol.ContainingSymbol is IMethodSymbol method && IsAllowedExternalParameterName(method, paramSymbol.Ordinal, paramName, symbols))
            {
                continue;
            }

            AddViolation(
                violations,
                "CT01",
                relativePath,
                parameter.Identifier.GetLocation(),
                parameter,
                $"CancellationToken parameter '{paramName}' is not named 'cancellationToken'",
                "rename parameter to 'cancellationToken'");
        }
    }

    private static bool IsAllowedExternalParameterName(
        IMethodSymbol method,
        int ordinal,
        string parameterName,
        KnownSymbols symbols)
    {
        string methodName = method.Name;
        if (method.IsOverride)
        {
            for (IMethodSymbol? overridden = method.OverriddenMethod; overridden is not null; overridden = overridden.OverriddenMethod)
            {
                if (parameterName == "stoppingToken"
                    && methodName == "ExecuteAsync"
                    && symbols.BackgroundService is not null
                    && SymbolEqualityComparer.Default.Equals(overridden.ContainingType, symbols.BackgroundService))
                {
                    return true;
                }

                if (overridden.DeclaringSyntaxReferences.IsEmpty
                    && ordinal < overridden.Parameters.Length)
                {
                    string baseParamName = overridden.Parameters[ordinal].Name;
                    if (baseParamName == parameterName)
                    {
                        return true;
                    }
                }
            }
        }

        foreach (IMethodSymbol explicitInterfaceMethod in method.ExplicitInterfaceImplementations)
        {
            if (explicitInterfaceMethod.DeclaringSyntaxReferences.IsEmpty
                && ordinal < explicitInterfaceMethod.Parameters.Length)
            {
                string ifaceParamName = explicitInterfaceMethod.Parameters[ordinal].Name;
                if (ifaceParamName == parameterName)
                {
                    return true;
                }
            }
        }

        if (method.ContainingType is not null)
        {
            foreach (INamedTypeSymbol iface in method.ContainingType.AllInterfaces)
            {
                foreach (ISymbol member in iface.GetMembers(methodName))
                {
                    if (member is not IMethodSymbol ifaceMethod)
                    {
                        continue;
                    }

                    ISymbol? implementation = method.ContainingType.FindImplementationForInterfaceMember(ifaceMethod);
                    if (SymbolEqualityComparer.Default.Equals(implementation, method)
                        && ifaceMethod.DeclaringSyntaxReferences.IsEmpty
                        && ordinal < ifaceMethod.Parameters.Length)
                    {
                        string ifaceParamName = ifaceMethod.Parameters[ordinal].Name;
                        if (ifaceParamName == parameterName)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    private static void CheckCT04NonLastToken(
        SyntaxNode root,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        bool hasAliasUsing,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        foreach (SyntaxNode memberNode in root.DescendantNodes())
        {
            ParameterListSyntax? parameterList = memberNode switch
            {
                MethodDeclarationSyntax m => m.ParameterList,
                ConstructorDeclarationSyntax c => c.ParameterList,
                LocalFunctionStatementSyntax lf => lf.ParameterList,
                _ => null
            };

            if (parameterList is null || parameterList.Parameters.Count < 2)
            {
                continue;
            }

            if (!hasAliasUsing)
            {
                bool maybeHasNonLastToken = false;
                for (int i = 0; i < parameterList.Parameters.Count - 1; i++)
                {
                    TypeSyntax? paramType = parameterList.Parameters[i].Type;
                    if (paramType is null || paramType.ToString().Contains("CancellationToken", StringComparison.Ordinal))
                    {
                        maybeHasNonLastToken = true;
                        break;
                    }
                }

                if (!maybeHasNonLastToken)
                {
                    continue;
                }
            }

            IMethodSymbol? methodSymbol = memberNode switch
            {
                MethodDeclarationSyntax m => semanticModel.GetDeclaredSymbol(m, cancellationToken),
                ConstructorDeclarationSyntax c => semanticModel.GetDeclaredSymbol(c, cancellationToken),
                LocalFunctionStatementSyntax lf => semanticModel.GetDeclaredSymbol(lf, cancellationToken) as IMethodSymbol,
                _ => null
            };

            if (methodSymbol is null || methodSymbol.Parameters.Length < 2)
            {
                continue;
            }

            IParameterSymbol? nonLastToken = null;
            for (int i = 0; i < methodSymbol.Parameters.Length - 1; i++)
            {
                IParameterSymbol candidate = methodSymbol.Parameters[i];
                string candidateParamName = candidate.Name;
                if (SymbolEqualityComparer.Default.Equals(candidate.Type, symbols.CancellationToken)
                    && candidateParamName != "_"
                    && !candidate.IsDiscard)
                {
                    nonLastToken = candidate;
                    break;
                }
            }

            if (nonLastToken is null)
            {
                continue;
            }

            bool lastIsToken = SymbolEqualityComparer.Default.Equals(
                methodSymbol.Parameters[^1].Type,
                symbols.CancellationToken);
            if (lastIsToken)
            {
                continue;
            }

            SyntaxNode? body = memberNode switch
            {
                MethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
                ConstructorDeclarationSyntax c => (SyntaxNode?)c.Body ?? c.ExpressionBody,
                LocalFunctionStatementSyntax lf => (SyntaxNode?)lf.Body ?? lf.ExpressionBody,
                _ => null
            };

            if (body is null)
            {
                continue;
            }

            InspectNonLastTokenBody(body, nonLastToken.Name, semanticModel, symbols, relativePath, violations, cancellationToken);
        }
    }

    private static void InspectNonLastTokenBody(
        SyntaxNode body,
        string tokenParamName,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        foreach (InvocationExpressionSyntax invocation in body.DescendantNodes(
                     node => ShouldDescendForOuterToken(node, body, semanticModel, symbols, cancellationToken))
                     .OfType<InvocationExpressionSyntax>())
        {
            if (IsInsideExpressionTree(invocation, semanticModel, symbols, cancellationToken))
            {
                continue;
            }

            IOperation? operation = semanticModel.GetOperation(invocation, cancellationToken);
            if (operation is not IInvocationOperation invocationOp)
            {
                continue;
            }

            IMethodSymbol target = invocationOp.TargetMethod;
            IArgumentOperation? tokenArg = null;
            foreach (IArgumentOperation arg in invocationOp.Arguments)
            {
                if (arg.Parameter is not null
                    && SymbolEqualityComparer.Default.Equals(arg.Parameter.Type, symbols.CancellationToken))
                {
                    tokenArg = arg;
                    break;
                }
            }

            if (tokenArg is not null)
            {
                if (tokenArg.ArgumentKind == ArgumentKind.DefaultValue)
                {
                    AddViolation(
                        violations,
                        "CT04",
                        relativePath,
                        invocation.GetLocation(),
                        invocation,
                        $"call to '{target.Name}' does not forward '{tokenParamName}'",
                        $"pass '{tokenParamName}' to '{target.Name}'");
                }

                continue;
            }

            if (HasCancellationTokenOverload(target, invocation.SpanStart, semanticModel, symbols))
            {
                AddViolation(
                    violations,
                    "CT04",
                    relativePath,
                    invocation.GetLocation(),
                    invocation,
                    $"call to '{target.Name}' does not forward '{tokenParamName}'",
                    $"pass '{tokenParamName}' to '{target.Name}'");
            }
        }
    }

    private static bool ShouldDescendForOuterToken(
        SyntaxNode node,
        SyntaxNode rootBody,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        CancellationToken cancellationToken)
    {
        if (node == rootBody)
        {
            return true;
        }

        if (node is LocalFunctionStatementSyntax localFn)
        {
            if (localFn.Modifiers.Any(SyntaxKind.StaticKeyword))
            {
                return false;
            }

            IMethodSymbol? localSymbol = semanticModel.GetDeclaredSymbol(localFn, cancellationToken) as IMethodSymbol;
            if (localSymbol is not null
                && localSymbol.Parameters.Any(p => SymbolEqualityComparer.Default.Equals(p.Type, symbols.CancellationToken)))
            {
                return false;
            }
        }

        if (node is AnonymousFunctionExpressionSyntax anonymous)
        {
            if (anonymous.Modifiers.Any(SyntaxKind.StaticKeyword))
            {
                return false;
            }

            IMethodSymbol? anonSymbol = semanticModel.GetSymbolInfo(anonymous, cancellationToken).Symbol as IMethodSymbol;
            if (anonSymbol is not null
                && anonSymbol.Parameters.Any(p => SymbolEqualityComparer.Default.Equals(p.Type, symbols.CancellationToken)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsInsideExpressionTree(
        SyntaxNode node,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        CancellationToken cancellationToken)
    {
        if (symbols.ExpressionOfT is null)
        {
            return false;
        }

        for (SyntaxNode? current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is AnonymousFunctionExpressionSyntax anonymous)
            {
                ITypeSymbol? convertedType = semanticModel.GetTypeInfo(anonymous, cancellationToken).ConvertedType;
                if (convertedType is INamedTypeSymbol named
                    && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, symbols.ExpressionOfT))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasCancellationTokenOverload(
        IMethodSymbol target,
        int position,
        SemanticModel semanticModel,
        KnownSymbols symbols)
    {
        IMethodSymbol compareTarget = target.MethodKind == MethodKind.ReducedExtension && target.ReducedFrom is not null
            ? target.ReducedFrom
            : target;

        if (compareTarget.ContainingType is null)
        {
            return false;
        }

        var candidateTypes = new List<INamedTypeSymbol>();
        for (INamedTypeSymbol? type = compareTarget.ContainingType; type is not null; type = type.BaseType)
        {
            candidateTypes.Add(type);
        }

        if (compareTarget.ContainingType.TypeKind == TypeKind.Interface)
        {
            candidateTypes.AddRange(compareTarget.ContainingType.AllInterfaces);
        }

        foreach (INamedTypeSymbol candidateType in candidateTypes)
        {
            foreach (ISymbol member in candidateType.GetMembers(compareTarget.Name))
            {
                if (member is not IMethodSymbol candidateMethod)
                {
                    continue;
                }

                if (candidateMethod.TypeParameters.Length != compareTarget.TypeParameters.Length)
                {
                    continue;
                }

                IMethodSymbol constructed = compareTarget.IsGenericMethod && candidateMethod.TypeParameters.Length > 0
                    ? candidateMethod.Construct([.. compareTarget.TypeArguments])
                    : candidateMethod;

                if (constructed.Parameters.Length != compareTarget.Parameters.Length + 1)
                {
                    continue;
                }

                if (!semanticModel.IsAccessible(position, constructed))
                {
                    continue;
                }

                if (MatchesParametersPlusOneToken(compareTarget.Parameters, constructed.Parameters, symbols))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesParametersPlusOneToken(
        ImmutableArray<IParameterSymbol> original,
        ImmutableArray<IParameterSymbol> candidate,
        KnownSymbols symbols)
    {
        int tokenCount = 0;
        int origIndex = 0;

        for (int candIndex = 0; candIndex < candidate.Length; candIndex++)
        {
            IParameterSymbol candParam = candidate[candIndex];
            if (origIndex < original.Length
                && candParam.RefKind == original[origIndex].RefKind
                && SymbolEqualityComparer.Default.Equals(candParam.Type, original[origIndex].Type))
            {
                origIndex++;
                continue;
            }

            if (tokenCount == 0
                && candParam.RefKind == RefKind.None
                && SymbolEqualityComparer.Default.Equals(candParam.Type, symbols.CancellationToken))
            {
                tokenCount++;
                continue;
            }

            return false;
        }

        return tokenCount == 1 && origIndex == original.Length;
    }

    private static void CheckCT05(
        SyntaxNode root,
        string treeSource,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        IReadOnlySet<MemberRuleKey> allowlist,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        if (symbols.ControllerBase is not null)
        {
            foreach (MethodDeclarationSyntax method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (method.AttributeLists.Count == 0
                    || !method.Modifiers.Any(SyntaxKind.PublicKeyword)
                    || method.Modifiers.Any(SyntaxKind.StaticKeyword))
                {
                    continue;
                }

                IMethodSymbol? methodSymbol = semanticModel.GetDeclaredSymbol(method, cancellationToken);
                if (methodSymbol is null
                    || methodSymbol.DeclaredAccessibility != Accessibility.Public
                    || methodSymbol.IsStatic
                    || !InheritsFrom(methodSymbol.ContainingType, symbols.ControllerBase))
                {
                    continue;
                }

                if (!HasHttpAttribute(methodSymbol, symbols) || !IsTaskOrValueTask(methodSymbol.ReturnType, symbols))
                {
                    continue;
                }

                bool hasToken = methodSymbol.Parameters.Any(
                    p => SymbolEqualityComparer.Default.Equals(p.Type, symbols.CancellationToken));
                string memberKey = GetMemberKey(method);
                var allowKey = new MemberRuleKey("CT05", relativePath, memberKey);

                if (!hasToken)
                {
                    AddViolation(
                        violations,
                        "CT05",
                        relativePath,
                        method.Identifier.GetLocation(),
                        method,
                        $"async controller action '{methodSymbol.Name}' has no CancellationToken parameter",
                        "add 'CancellationToken cancellationToken' or allowlist with reason");
                }
                else if (allowlist.Contains(allowKey))
                {
                    AddViolation(
                        violations,
                        "CT05",
                        relativePath,
                        method.Identifier.GetLocation(),
                        method,
                        $"allowlisted CT05 action '{methodSymbol.Name}' takes a CancellationToken parameter",
                        "remove the CancellationToken parameter or remove the CT05 allowlist entry",
                        bypassAllowlist: true);
                }
            }
        }

        if (symbols.HttpContext is null || !treeSource.Contains("RequestAborted", StringComparison.Ordinal))
        {
            return;
        }

        foreach (SyntaxNode node in root.DescendantNodes())
        {
            string? memberName = node switch
            {
                MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
                _ => null
            };

            if (memberName != "RequestAborted")
            {
                continue;
            }

            if (node.Parent is AssignmentExpressionSyntax assignment
                && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                && assignment.Left == node)
            {
                continue;
            }

            ISymbol? symbol = semanticModel.GetSymbolInfo(node, cancellationToken).Symbol;
            if (symbol is IPropertySymbol property
                && InheritsFrom(property.ContainingType, symbols.HttpContext))
            {
                string propertyName = property.Name;
                if (propertyName == "RequestAborted")
                {
                    AddViolation(
                        violations,
                        "CT05",
                        relativePath,
                        node.GetLocation(),
                        node,
                        "direct read of HttpContext.RequestAborted",
                        "accept 'CancellationToken cancellationToken' as a parameter");
                }
            }
        }
    }

    private static bool HasHttpAttribute(IMethodSymbol methodSymbol, KnownSymbols symbols)
    {
        foreach (AttributeData attribute in methodSymbol.GetAttributes())
        {
            INamedTypeSymbol? attrClass = attribute.AttributeClass;
            if (attrClass is null)
            {
                continue;
            }

            if (symbols.HttpMethodAttribute is not null && InheritsFrom(attrClass, symbols.HttpMethodAttribute))
            {
                return true;
            }

            string attrTypeName = attrClass.Name;
            if (attrTypeName.StartsWith("Http", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void CheckCT06(
        SyntaxNode root,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        bool isTestProjectFile = relativePath.StartsWith(Program.RequiredProjects[1].Folder + "/", StringComparison.Ordinal);

        foreach (SyntaxNode node in root.DescendantNodes())
        {
            if (node is MemberAccessExpressionSyntax access)
            {
                string memberIdentifier = access.Name.Identifier.ValueText;
                if (memberIdentifier != nameof(CancellationToken.None))
                {
                    continue;
                }
            }
            else if (node is IdentifierNameSyntax identifier)
            {
                string identifierKey = identifier.Identifier.ValueText;
                if (identifierKey != nameof(CancellationToken.None))
                {
                    continue;
                }

                if (identifier.Parent is MemberAccessExpressionSyntax parentAccess
                    && ReferenceEquals(parentAccess.Name, identifier))
                {
                    continue;
                }
            }
            else
            {
                continue;
            }

            ISymbol? symbol = semanticModel.GetSymbolInfo(node, cancellationToken).Symbol;
            if (symbol is IPropertySymbol property
                && SymbolEqualityComparer.Default.Equals(property.ContainingType, symbols.CancellationToken))
            {
                string propertyName = property.Name;
                if (propertyName == nameof(CancellationToken.None))
                {
                    if (isTestProjectFile)
                    {
                        bool hasTokenInScope = false;
                        bool isStaticContext = false;
                        bool reachedMember = false;
                        SyntaxNode? staticBoundary = null;

                        for (SyntaxNode? executable = FindEnclosingExecutable(node);
                             executable is not null && executable is not CompilationUnitSyntax;
                             executable = FindEnclosingExecutable(executable))
                        {
                            IMethodSymbol? executableSymbol = executable switch
                            {
                                AnonymousFunctionExpressionSyntax anonymous => semanticModel.GetSymbolInfo(anonymous, cancellationToken).Symbol as IMethodSymbol,
                                LocalFunctionStatementSyntax localFn => semanticModel.GetDeclaredSymbol(localFn, cancellationToken) as IMethodSymbol,
                                _ => semanticModel.GetDeclaredSymbol(executable, cancellationToken) as IMethodSymbol
                            };

                            if (executableSymbol is not null)
                            {
                                foreach (IParameterSymbol parameter in executableSymbol.Parameters)
                                {
                                    string parameterName = parameter.Name;
                                    if (!parameter.IsDiscard
                                        && parameterName != "_"
                                        && SymbolEqualityComparer.Default.Equals(parameter.Type, symbols.CancellationToken))
                                    {
                                        hasTokenInScope = true;
                                        break;
                                    }
                                }

                                if (hasTokenInScope)
                                {
                                    break;
                                }
                            }

                            if (executable is AnonymousFunctionExpressionSyntax anonExpr)
                            {
                                if (anonExpr.Modifiers.Any(SyntaxKind.StaticKeyword))
                                {
                                    isStaticContext = true;
                                    staticBoundary = anonExpr;
                                    break;
                                }
                            }
                            else if (executable is LocalFunctionStatementSyntax localFunction)
                            {
                                if (localFunction.Modifiers.Any(SyntaxKind.StaticKeyword))
                                {
                                    isStaticContext = true;
                                    staticBoundary = localFunction;
                                    break;
                                }
                            }
                            else
                            {
                                if (executableSymbol is not null && executableSymbol.IsStatic)
                                {
                                    isStaticContext = true;
                                }

                                reachedMember = true;
                                break;
                            }
                        }

                        if (!hasTokenInScope)
                        {
                            foreach (ISymbol candidate in semanticModel.LookupSymbols(node.SpanStart))
                            {
                                if (candidate is ILocalSymbol local
                                    && SymbolEqualityComparer.Default.Equals(local.Type, symbols.CancellationToken))
                                {
                                    string localIdentifier = local.Name;
                                    if (localIdentifier == "_")
                                    {
                                        continue;
                                    }

                                    foreach (SyntaxReference declRef in local.DeclaringSyntaxReferences)
                                    {
                                        SyntaxNode declSyntax = declRef.GetSyntax(cancellationToken);
                                        if (staticBoundary is not null && !staticBoundary.Span.Contains(declSyntax.Span))
                                        {
                                            continue;
                                        }

                                        bool declaredBeforeSite = declSyntax is ForEachStatementSyntax forEach
                                            ? forEach.Statement.Span.Contains(node.Span)
                                            : declSyntax.Span.End <= node.SpanStart;
                                        if (declaredBeforeSite)
                                        {
                                            hasTokenInScope = true;
                                            break;
                                        }
                                    }

                                    if (hasTokenInScope)
                                    {
                                        break;
                                    }
                                }
                                else if (candidate is IParameterSymbol parameter
                                    && staticBoundary is null
                                    && !isStaticContext
                                    && !parameter.IsDiscard
                                    && SymbolEqualityComparer.Default.Equals(parameter.Type, symbols.CancellationToken))
                                {
                                    string paramName = parameter.Name;
                                    if (paramName != "_")
                                    {
                                        hasTokenInScope = true;
                                        break;
                                    }
                                }
                            }
                        }

                        if (!hasTokenInScope)
                        {
                            bool canAccessInstanceMembers = reachedMember && !isStaticContext;
                            INamedTypeSymbol? enclosingType = GetEnclosingType(node, semanticModel, cancellationToken);
                            for (INamedTypeSymbol? type = enclosingType; type is not null && !hasTokenInScope; type = type.BaseType)
                            {
                                foreach (ISymbol member in type.GetMembers())
                                {
                                    if (!canAccessInstanceMembers && !member.IsStatic)
                                    {
                                        continue;
                                    }

                                    if (!semanticModel.IsAccessible(node.SpanStart, member))
                                    {
                                        continue;
                                    }

                                    bool isTokenMember = member is IFieldSymbol field
                                        && !field.IsImplicitlyDeclared
                                        && SymbolEqualityComparer.Default.Equals(field.Type, symbols.CancellationToken);

                                    if (!isTokenMember
                                        && member is IPropertySymbol prop
                                        && !prop.IsIndexer
                                        && prop.GetMethod is not null
                                        && semanticModel.IsAccessible(node.SpanStart, prop.GetMethod)
                                        && SymbolEqualityComparer.Default.Equals(prop.Type, symbols.CancellationToken))
                                    {
                                        isTokenMember = true;
                                    }

                                    if (!isTokenMember)
                                    {
                                        continue;
                                    }

                                    bool insideOwnDeclaration = false;
                                    foreach (SyntaxReference declRef in member.DeclaringSyntaxReferences)
                                    {
                                        SyntaxNode declSyntax = declRef.GetSyntax(cancellationToken);
                                        if (ReferenceEquals(declSyntax.SyntaxTree, node.SyntaxTree)
                                            && declSyntax.Span.Contains(node.Span))
                                        {
                                            insideOwnDeclaration = true;
                                            break;
                                        }
                                    }

                                    if (!insideOwnDeclaration)
                                    {
                                        hasTokenInScope = true;
                                        break;
                                    }
                                }
                            }
                        }

                        if (!hasTokenInScope)
                        {
                            continue;
                        }
                    }

                    AddViolation(
                        violations,
                        "CT06",
                        relativePath,
                        node.GetLocation(),
                        node,
                        "use of CancellationToken.None",
                        "forward an in-scope CancellationToken or allowlist with reason");
                }
            }
        }
    }

    private static void CheckCT07(
        SyntaxNode root,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        bool hasAliasUsing,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        if (symbols.CancellationTokenSource is null)
        {
            return;
        }

        foreach (BaseObjectCreationExpressionSyntax creation in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            if (creation.ArgumentList is null || creation.ArgumentList.Arguments.Count == 0)
            {
                continue;
            }

            if (!hasAliasUsing
                && creation is ObjectCreationExpressionSyntax explicitCreation
                && !explicitCreation.Type.ToString().Contains("CancellationTokenSource", StringComparison.Ordinal))
            {
                continue;
            }

            ITypeSymbol? type = semanticModel.GetTypeInfo(creation, cancellationToken).Type;
            if (SymbolEqualityComparer.Default.Equals(type, symbols.CancellationTokenSource))
            {
                AddViolation(
                    violations,
                    "CT07",
                    relativePath,
                    creation.GetLocation(),
                    creation,
                    "bare 'new CancellationTokenSource(...)' with timeout argument",
                    "use 'CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)' with 'CancelAfter(...)'");
            }
        }
    }

    private static void CheckCT08(
        SyntaxNode root,
        SemanticModel semanticModel,
        Compilation compilation,
        KnownSymbols symbols,
        bool hasAliasUsing,
        Dictionary<IFieldSymbol, bool> disposedFieldCache,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        if (symbols.CancellationTokenSource is null)
        {
            return;
        }

        foreach (SyntaxNode node in root.DescendantNodes())
        {
            bool isCtsCreation = false;
            if (node is BaseObjectCreationExpressionSyntax creation)
            {
                if (!hasAliasUsing
                    && creation is ObjectCreationExpressionSyntax explicitCreation
                    && !explicitCreation.Type.ToString().Contains("CancellationTokenSource", StringComparison.Ordinal))
                {
                    continue;
                }

                ITypeSymbol? type = semanticModel.GetTypeInfo(creation, cancellationToken).Type;
                isCtsCreation = SymbolEqualityComparer.Default.Equals(type, symbols.CancellationTokenSource);
            }
            else if (node is InvocationExpressionSyntax invocation)
            {
                string? invokedMethodName = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    _ => null
                };

                if (invokedMethodName == nameof(CancellationTokenSource.CreateLinkedTokenSource))
                {
                    ISymbol? symbol = semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol;
                    if (symbol is IMethodSymbol method
                        && SymbolEqualityComparer.Default.Equals(method.ContainingType, symbols.CancellationTokenSource))
                    {
                        string symbolMethodName = method.Name;
                        isCtsCreation = symbolMethodName == nameof(CancellationTokenSource.CreateLinkedTokenSource);
                    }
                }
            }

            if (!isCtsCreation)
            {
                continue;
            }

            if (IsInUsingDeclarationOrStatement(node))
            {
                continue;
            }

            if (IsLocalDisposedInFinally(node, semanticModel, cancellationToken))
            {
                continue;
            }

            if (IsFieldDisposedInTypeDispose(node, semanticModel, compilation, disposedFieldCache, cancellationToken))
            {
                continue;
            }

            AddViolation(
                violations,
                "CT08",
                relativePath,
                node.GetLocation(),
                node,
                "CancellationTokenSource is not disposed via using, finally, or type Dispose",
                "declare with 'using' or dispose in 'finally' or 'Dispose'");
        }
    }

    private static bool IsInUsingDeclarationOrStatement(SyntaxNode node)
    {
        SyntaxNode? current = node.Parent;
        while (current is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax)
        {
            current = current.Parent;
        }

        if (current is UsingStatementSyntax)
        {
            return true;
        }

        if (current is AssignmentExpressionSyntax && current.Parent is UsingStatementSyntax)
        {
            return true;
        }

        if (current is EqualsValueClauseSyntax
            && current.Parent is VariableDeclaratorSyntax declarator
            && declarator.Parent is VariableDeclarationSyntax declaration)
        {
            if (declaration.Parent is UsingStatementSyntax)
            {
                return true;
            }

            if (declaration.Parent is LocalDeclarationStatementSyntax localDecl
                && localDecl.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLocalDisposedInFinally(
        SyntaxNode creationNode,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        ILocalSymbol? targetLocal = GetAssignedLocal(creationNode, semanticModel, cancellationToken);
        if (targetLocal is null)
        {
            return false;
        }

        SyntaxNode? enclosingExecutable = FindEnclosingExecutable(creationNode);
        if (enclosingExecutable is null)
        {
            return false;
        }

        foreach (FinallyClauseSyntax finallyClause in enclosingExecutable.DescendantNodes().OfType<FinallyClauseSyntax>())
        {
            if (BlockDisposesSymbol(finallyClause.Block, targetLocal, semanticModel, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static ILocalSymbol? GetAssignedLocal(
        SyntaxNode creationNode,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        SyntaxNode? parent = creationNode.Parent;
        while (parent is ParenthesizedExpressionSyntax)
        {
            parent = parent.Parent;
        }

        if (parent is EqualsValueClauseSyntax && parent.Parent is VariableDeclaratorSyntax declarator)
        {
            return semanticModel.GetDeclaredSymbol(declarator, cancellationToken) as ILocalSymbol;
        }

        if (parent is AssignmentExpressionSyntax assignment
            && ReferenceEquals(UnwrapParens(assignment.Right), creationNode))
        {
            return semanticModel.GetSymbolInfo(assignment.Left, cancellationToken).Symbol as ILocalSymbol;
        }

        return null;
    }

    private static SyntaxNode? FindEnclosingExecutable(SyntaxNode node)
    {
        for (SyntaxNode? current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is MethodDeclarationSyntax
                or ConstructorDeclarationSyntax
                or DestructorDeclarationSyntax
                or AccessorDeclarationSyntax
                or LocalFunctionStatementSyntax
                or AnonymousFunctionExpressionSyntax
                or CompilationUnitSyntax)
            {
                return current;
            }
        }

        return null;
    }

    private static bool IsFieldDisposedInTypeDispose(
        SyntaxNode creationNode,
        SemanticModel semanticModel,
        Compilation compilation,
        Dictionary<IFieldSymbol, bool> cache,
        CancellationToken cancellationToken)
    {
        IFieldSymbol? targetField = GetAssignedField(creationNode, semanticModel, cancellationToken);
        if (targetField is null)
        {
            return false;
        }

        INamedTypeSymbol? enclosingType = GetEnclosingType(creationNode, semanticModel, cancellationToken);
        if (enclosingType is null || !SymbolEqualityComparer.Default.Equals(targetField.ContainingType, enclosingType))
        {
            return false;
        }

        if (cache.TryGetValue(targetField, out bool cached))
        {
            return cached;
        }

        bool disposed = CheckTypeDisposeMethods(enclosingType, targetField, compilation, cancellationToken);
        cache[targetField] = disposed;
        return disposed;
    }

    private static IFieldSymbol? GetAssignedField(
        SyntaxNode creationNode,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        SyntaxNode? parent = creationNode.Parent;
        while (parent is ParenthesizedExpressionSyntax)
        {
            parent = parent.Parent;
        }

        if (parent is EqualsValueClauseSyntax
            && parent.Parent is VariableDeclaratorSyntax declarator
            && declarator.Parent is VariableDeclarationSyntax declaration
            && declaration.Parent is FieldDeclarationSyntax)
        {
            return semanticModel.GetDeclaredSymbol(declarator, cancellationToken) as IFieldSymbol;
        }

        if (parent is AssignmentExpressionSyntax assignment
            && ReferenceEquals(UnwrapParens(assignment.Right), creationNode))
        {
            return semanticModel.GetSymbolInfo(assignment.Left, cancellationToken).Symbol as IFieldSymbol;
        }

        return null;
    }

    private static INamedTypeSymbol? GetEnclosingType(
        SyntaxNode node,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        BaseTypeDeclarationSyntax? typeDecl = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
        return typeDecl is not null
            ? semanticModel.GetDeclaredSymbol(typeDecl, cancellationToken)
            : null;
    }

    private static bool CheckTypeDisposeMethods(
        INamedTypeSymbol enclosingType,
        IFieldSymbol targetField,
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        foreach (ISymbol member in enclosingType.GetMembers())
        {
            if (member is not IMethodSymbol method)
            {
                continue;
            }

            bool isDisposeMethod = method.Name is "Dispose" or "DisposeAsync"
                || method.ExplicitInterfaceImplementations.Any(m => m.Name is "Dispose" or "DisposeAsync");
            if (!isDisposeMethod)
            {
                continue;
            }

            foreach (SyntaxReference syntaxRef in method.DeclaringSyntaxReferences)
            {
                SyntaxNode methodSyntax = syntaxRef.GetSyntax(cancellationToken);
                SemanticModel model = compilation.GetSemanticModel(syntaxRef.SyntaxTree);
                if (BlockDisposesSymbol(methodSyntax, targetField, model, cancellationToken))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool BlockDisposesSymbol(
        SyntaxNode blockRoot,
        ISymbol targetSymbol,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var aliasLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);

        foreach (VariableDeclaratorSyntax declarator in blockRoot.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (declarator.Initializer is not null
                && ExpressionReferencesSymbol(declarator.Initializer.Value, targetSymbol, semanticModel, cancellationToken))
            {
                if (semanticModel.GetDeclaredSymbol(declarator, cancellationToken) is ILocalSymbol aliasLocal)
                {
                    aliasLocals.Add(aliasLocal);
                }
            }
        }

        foreach (AssignmentExpressionSyntax assignment in blockRoot.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (ExpressionReferencesSymbol(assignment.Right, targetSymbol, semanticModel, cancellationToken))
            {
                if (semanticModel.GetSymbolInfo(assignment.Left, cancellationToken).Symbol is ILocalSymbol aliasLocal)
                {
                    aliasLocals.Add(aliasLocal);
                }
            }
        }

        foreach (InvocationExpressionSyntax invocation in blockRoot.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            string? methodName = invocation.Expression switch
            {
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                _ => null
            };

            if (methodName != "Dispose")
            {
                continue;
            }

            ExpressionSyntax? receiver = GetInvocationReceiver(invocation);
            if (receiver is null)
            {
                continue;
            }

            if (ExpressionReferencesSymbol(receiver, targetSymbol, semanticModel, cancellationToken))
            {
                return true;
            }

            ISymbol? receiverSymbol = semanticModel.GetSymbolInfo(receiver, cancellationToken).Symbol;
            if (receiverSymbol is ILocalSymbol localReceiver && aliasLocals.Contains(localReceiver))
            {
                return true;
            }
        }

        return false;
    }

    private static ExpressionSyntax? GetInvocationReceiver(InvocationExpressionSyntax invocation)
    {
        if (invocation.Expression is MemberAccessExpressionSyntax ma)
        {
            return ma.Expression;
        }

        if (invocation.Expression is MemberBindingExpressionSyntax
            && invocation.Parent is ConditionalAccessExpressionSyntax conditional)
        {
            return conditional.Expression;
        }

        return null;
    }

    private static bool ExpressionReferencesSymbol(
        ExpressionSyntax expression,
        ISymbol targetSymbol,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        ExpressionSyntax unwrapped = UnwrapParens(expression);
        ISymbol? directSymbol = semanticModel.GetSymbolInfo(unwrapped, cancellationToken).Symbol;
        if (directSymbol is not null && SymbolEqualityComparer.Default.Equals(directSymbol, targetSymbol))
        {
            return true;
        }

        if (unwrapped is InvocationExpressionSyntax call
            && call.Expression is MemberAccessExpressionSyntax ma
            && call.ArgumentList.Arguments.Count >= 1)
        {
            string callMethodName = ma.Name.Identifier.ValueText;
            if (callMethodName == nameof(Interlocked.Exchange))
            {
                ISymbol? refArgSymbol = semanticModel.GetSymbolInfo(call.ArgumentList.Arguments[0].Expression, cancellationToken).Symbol;
                if (refArgSymbol is not null && SymbolEqualityComparer.Default.Equals(refArgSymbol, targetSymbol))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void CheckCT09(
        SyntaxNode root,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        foreach (CatchClauseSyntax catchClause in root.DescendantNodes().OfType<CatchClauseSyntax>())
        {
            if (catchClause.Declaration is null)
            {
                continue;
            }

            ITypeSymbol? caughtType = semanticModel.GetTypeInfo(catchClause.Declaration.Type, cancellationToken).Type;
            if (caughtType is null)
            {
                continue;
            }

            if (symbols.TaskCanceledException is not null
                && SymbolEqualityComparer.Default.Equals(caughtType, symbols.TaskCanceledException))
            {
                AddViolation(
                    violations,
                    "CT09",
                    relativePath,
                    catchClause.CatchKeyword.GetLocation(),
                    catchClause,
                    "catching TaskCanceledException instead of OperationCanceledException",
                    "catch OperationCanceledException");
                continue;
            }

            if (symbols.OperationCanceledException is not null
                && SymbolEqualityComparer.Default.Equals(caughtType, symbols.OperationCanceledException)
                && catchClause.Filter is null
                && !BlockContainsThrow(catchClause.Block))
            {
                AddViolation(
                    violations,
                    "CT09",
                    relativePath,
                    catchClause.CatchKeyword.GetLocation(),
                    catchClause,
                    "catching OperationCanceledException without 'when' filter or 'throw'",
                    "rethrow, add a 'when' filter, or allowlist with reason");
            }
        }
    }

    private static bool BlockContainsThrow(BlockSyntax block)
    {
        foreach (SyntaxNode node in block.DescendantNodes(
                     child => child is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax))
        {
            if (node is ThrowStatementSyntax or ThrowExpressionSyntax)
            {
                return true;
            }
        }

        return false;
    }

    private static void CheckCT10(
        SyntaxNode root,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        HashSet<int> commentLines,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            Location? nameLocation = null;
            if (invocation.Expression is MemberAccessExpressionSyntax ma)
            {
                string memberMethodName = ma.Name.Identifier.ValueText;
                if (memberMethodName == nameof(Task.WaitAsync))
                {
                    nameLocation = ma.Name.GetLocation();
                }
            }
            else if (invocation.Expression is MemberBindingExpressionSyntax mb)
            {
                string memberMethodName = mb.Name.Identifier.ValueText;
                if (memberMethodName == nameof(Task.WaitAsync))
                {
                    nameLocation = mb.Name.GetLocation();
                }
            }

            if (nameLocation is null)
            {
                continue;
            }

            ISymbol? symbol = semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol;
            if (symbol is not IMethodSymbol method)
            {
                continue;
            }

            string resolvedMethodName = method.Name;
            if (resolvedMethodName != nameof(Task.WaitAsync))
            {
                continue;
            }

            ITypeSymbol? ownerType = method.ReceiverType ?? method.ContainingType;
            if (!IsTaskOrValueTask(ownerType, symbols))
            {
                continue;
            }

            bool passesToken = false;
            foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
            {
                ITypeSymbol? argType = semanticModel.GetTypeInfo(argument.Expression, cancellationToken).ConvertedType;
                if (SymbolEqualityComparer.Default.Equals(argType, symbols.CancellationToken))
                {
                    passesToken = true;
                    break;
                }
            }

            if (!passesToken)
            {
                continue;
            }

            int line = nameLocation.GetLineSpan().StartLinePosition.Line;
            if (commentLines.Contains(line) || commentLines.Contains(line - 1))
            {
                continue;
            }

            AddViolation(
                violations,
                "CT10",
                relativePath,
                nameLocation,
                invocation,
                "WaitAsync(CancellationToken) call has no comment naming the uncancelable call",
                "pass the token directly or add a comment explaining why WaitAsync is needed");
        }
    }

    private static HashSet<int> CollectCommentLines(SyntaxNode root)
    {
        var lines = new HashSet<int>();
        foreach (SyntaxTrivia trivia in root.DescendantTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
                && !trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
                && !trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
                && !trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
            {
                continue;
            }

            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia))
            {
                string body = trivia.ToString().TrimStart('/').Trim();
                if (body.StartsWith("expect:", StringComparison.OrdinalIgnoreCase)
                    || body.StartsWith("self-test-allowlist:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            FileLinePositionSpan span = trivia.GetLocation().GetLineSpan();
            for (int line = span.StartLinePosition.Line; line <= span.EndLinePosition.Line; line++)
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    private static void CheckCT11(
        SyntaxNode root,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        string relativePath,
        List<Violation> violations,
        CancellationToken cancellationToken)
    {
        if (symbols.CancellationTokenSource is null)
        {
            return;
        }

        foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            string? methodName = invocation.Expression switch
            {
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                _ => null
            };

            if (methodName != "CancelAfter" || invocation.ArgumentList.Arguments.Count == 0)
            {
                continue;
            }

            ISymbol? symbol = semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol;
            if (symbol is not IMethodSymbol method
                || !SymbolEqualityComparer.Default.Equals(method.ContainingType, symbols.CancellationTokenSource))
            {
                continue;
            }

            string resolvedMethodName = method.Name;
            if (resolvedMethodName != nameof(CancellationTokenSource.CancelAfter))
            {
                continue;
            }

            ExpressionSyntax argumentExpression = invocation.ArgumentList.Arguments[0].Expression;
            if (IsDateTimeSubtraction(argumentExpression, semanticModel, symbols, allowLocalLookup: true, cancellationToken))
            {
                AddViolation(
                    violations,
                    "CT11",
                    relativePath,
                    invocation.GetLocation(),
                    invocation,
                    "CancelAfter called with subtraction of two DateTime/DateTimeOffset values",
                    "use a single duration or compare against the stored absolute expiry");
            }
        }
    }

    private static bool IsDateTimeSubtraction(
        ExpressionSyntax expression,
        SemanticModel semanticModel,
        KnownSymbols symbols,
        bool allowLocalLookup,
        CancellationToken cancellationToken)
    {
        ExpressionSyntax unwrapped = UnwrapParens(expression);

        if (unwrapped is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.SubtractExpression))
        {
            ITypeSymbol? leftType = semanticModel.GetTypeInfo(binary.Left, cancellationToken).Type;
            ITypeSymbol? rightType = semanticModel.GetTypeInfo(binary.Right, cancellationToken).Type;
            return IsDateTimeOrOffset(leftType, symbols) && IsDateTimeOrOffset(rightType, symbols);
        }

        if (unwrapped is InvocationExpressionSyntax call
            && call.Expression is MemberAccessExpressionSyntax ma
            && call.ArgumentList.Arguments.Count == 1)
        {
            string callMethodName = ma.Name.Identifier.ValueText;
            if (callMethodName == nameof(DateTime.Subtract))
            {
                ITypeSymbol? receiverType = semanticModel.GetTypeInfo(ma.Expression, cancellationToken).Type;
                ITypeSymbol? argType = semanticModel.GetTypeInfo(call.ArgumentList.Arguments[0].Expression, cancellationToken).Type;
                return IsDateTimeOrOffset(receiverType, symbols) && IsDateTimeOrOffset(argType, symbols);
            }
        }

        if (allowLocalLookup && unwrapped is IdentifierNameSyntax identifier)
        {
            ISymbol? symbol = semanticModel.GetSymbolInfo(identifier, cancellationToken).Symbol;
            if (symbol is ILocalSymbol local && local.DeclaringSyntaxReferences.Length == 1)
            {
                SyntaxNode declNode = local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
                if (declNode is VariableDeclaratorSyntax declarator && declarator.Initializer is not null)
                {
                    return IsDateTimeSubtraction(
                        declarator.Initializer.Value,
                        semanticModel,
                        symbols,
                        allowLocalLookup: false,
                        cancellationToken);
                }
            }
        }

        return false;
    }

    private static bool IsDateTimeOrOffset(ITypeSymbol? type, KnownSymbols symbols)
    {
        if (type is null)
        {
            return false;
        }

        if (type is INamedTypeSymbol named
            && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && named.TypeArguments.Length == 1)
        {
            type = named.TypeArguments[0];
        }

        return (symbols.DateTime is not null && SymbolEqualityComparer.Default.Equals(type, symbols.DateTime))
            || (symbols.DateTimeOffset is not null && SymbolEqualityComparer.Default.Equals(type, symbols.DateTimeOffset));
    }

    private static ExpressionSyntax UnwrapParens(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parens)
        {
            expression = parens.Expression;
        }

        return expression;
    }

    private static bool InheritsFrom(INamedTypeSymbol? type, INamedTypeSymbol baseType)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTaskOrValueTask(ITypeSymbol? type, KnownSymbols symbols)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        INamedTypeSymbol original = named.OriginalDefinition;
        return (symbols.Task is not null && SymbolEqualityComparer.Default.Equals(original, symbols.Task))
            || (symbols.TaskOfT is not null && SymbolEqualityComparer.Default.Equals(original, symbols.TaskOfT))
            || (symbols.ValueTask is not null && SymbolEqualityComparer.Default.Equals(original, symbols.ValueTask))
            || (symbols.ValueTaskOfT is not null && SymbolEqualityComparer.Default.Equals(original, symbols.ValueTaskOfT));
    }

    private static void AddViolation(
        List<Violation> violations,
        string ruleId,
        string relativePath,
        Location location,
        SyntaxNode node,
        string what,
        string instead,
        bool bypassAllowlist = false)
    {
        FileLinePositionSpan span = location.GetLineSpan();
        violations.Add(new Violation(
            ruleId,
            relativePath,
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1,
            GetMemberKey(node),
            what,
            instead,
            bypassAllowlist));
    }

    private sealed class KnownSymbols
    {
        internal KnownSymbols(Compilation compilation)
        {
            CancellationToken = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
            CancellationTokenSource = compilation.GetTypeByMetadataName("System.Threading.CancellationTokenSource");
            Task = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
            TaskOfT = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
            ValueTask = compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask");
            ValueTaskOfT = compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");
            ControllerBase = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Mvc.ControllerBase");
            HttpMethodAttribute = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute");
            HttpContext = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Http.HttpContext");
            BackgroundService = compilation.GetTypeByMetadataName("Microsoft.Extensions.Hosting.BackgroundService");
            TaskCanceledException = compilation.GetTypeByMetadataName("System.Threading.Tasks.TaskCanceledException");
            OperationCanceledException = compilation.GetTypeByMetadataName("System.OperationCanceledException");
            DateTime = compilation.GetTypeByMetadataName("System.DateTime");
            DateTimeOffset = compilation.GetTypeByMetadataName("System.DateTimeOffset");
            ExpressionOfT = compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");
        }

        internal INamedTypeSymbol? CancellationToken { get; }
        internal INamedTypeSymbol? CancellationTokenSource { get; }
        internal INamedTypeSymbol? Task { get; }
        internal INamedTypeSymbol? TaskOfT { get; }
        internal INamedTypeSymbol? ValueTask { get; }
        internal INamedTypeSymbol? ValueTaskOfT { get; }
        internal INamedTypeSymbol? ControllerBase { get; }
        internal INamedTypeSymbol? HttpMethodAttribute { get; }
        internal INamedTypeSymbol? HttpContext { get; }
        internal INamedTypeSymbol? BackgroundService { get; }
        internal INamedTypeSymbol? TaskCanceledException { get; }
        internal INamedTypeSymbol? OperationCanceledException { get; }
        internal INamedTypeSymbol? DateTime { get; }
        internal INamedTypeSymbol? DateTimeOffset { get; }
        internal INamedTypeSymbol? ExpressionOfT { get; }
    }
}
