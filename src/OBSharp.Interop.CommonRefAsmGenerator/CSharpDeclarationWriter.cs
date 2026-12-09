using System.Globalization;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace OBSharp.Interop.CommonRefAsmGenerator;

/// <summary>
/// Builds a metadata-only compilation from the selected API symbols.
/// </summary>
public static class CSharpDeclarationWriter
{
    private static readonly HashSet<string> PreservedAttributes =
    [
        with(StringComparer.Ordinal),
        "System.Diagnostics.CodeAnalysis.AllowNullAttribute",
        "System.Diagnostics.CodeAnalysis.DisallowNullAttribute",
        "System.Diagnostics.CodeAnalysis.MaybeNullAttribute",
        "System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute",
        "System.Diagnostics.CodeAnalysis.MemberNotNullAttribute",
        "System.Diagnostics.CodeAnalysis.MemberNotNullWhenAttribute",
        "System.Diagnostics.CodeAnalysis.NotNullAttribute",
        "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute",
        "System.Diagnostics.CodeAnalysis.NotNullWhenAttribute",
        "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute",
        "System.Diagnostics.ConditionalAttribute",
        "System.FlagsAttribute",
        "System.ObsoleteAttribute",
        "System.Reflection.DefaultMemberAttribute",
        "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute",
        "System.Runtime.CompilerServices.DateTimeConstantAttribute",
        "System.Runtime.CompilerServices.DecimalConstantAttribute",
        "System.Runtime.CompilerServices.IndexerNameAttribute",
        "System.Runtime.CompilerServices.IsByRefLikeAttribute",
        "System.Runtime.CompilerServices.IsReadOnlyAttribute",
        "System.Runtime.CompilerServices.MethodImplAttribute",
        "System.Runtime.CompilerServices.RequiredMemberAttribute",
        "System.Runtime.InteropServices.DllImportAttribute",
        "System.Runtime.InteropServices.FieldOffsetAttribute",
        "System.Runtime.InteropServices.LibraryImportAttribute",
        "System.Runtime.InteropServices.MarshalAsAttribute",
        "System.Runtime.InteropServices.OptionalAttribute",
        "System.Runtime.InteropServices.PreserveSigAttribute",
        "System.Runtime.InteropServices.StructLayoutAttribute",
        "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
    ];

    private static readonly SymbolDisplayFormat TypeFormat =
        SymbolDisplayFormat.FullyQualifiedFormat
            .WithMiscellaneousOptions(
                SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier |
                SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    public static CSharpCompilation CreateCompilation(
        string assemblyName,
        IEnumerable<ISymbol> symbols,
        IEnumerable<MetadataReference> references,
        CSharpParseOptions? parseOptions = null,
        NullableContextOptions nullableContextOptions = NullableContextOptions.Enable)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        ArgumentNullException.ThrowIfNull(references);

        var selectedSymbols = symbols
            .Where(IsSourceRepresentableSymbol)
            .ToHashSet(SymbolEqualityComparer.Default);
        var types = selectedSymbols
            .OfType<INamedTypeSymbol>()
            .Where(type => type.ContainingType is null)
            .OrderBy(type => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), StringComparer.Ordinal)
            .ToArray();

        var root = SyntaxFactory.CompilationUnit()
            .WithMembers(SyntaxFactory.List(types
                .Select(type => CreateNamespacedType(type, selectedSymbols))));

        var tree = CSharpSyntaxTree.Create(
            root,
            parseOptions ?? new(LanguageVersion.Latest));

        return CSharpCompilation.Create(
            assemblyName,
            [tree],
            references,
            new(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: nullableContextOptions,
                optimizationLevel: OptimizationLevel.Release,
                allowUnsafe: true));
    }

    private static MemberDeclarationSyntax CreateNamespacedType(
        INamedTypeSymbol type,
        HashSet<ISymbol> selectedSymbols)
    {
        var declaration = CreateTypeDeclaration(type, selectedSymbols);
        if (type.ContainingNamespace.IsGlobalNamespace)
            return declaration;

        return SyntaxFactory.NamespaceDeclaration(
                SyntaxFactory.ParseName(type.ContainingNamespace.ToDisplayString()))
            .WithMembers(SyntaxFactory.SingletonList(declaration));
    }

    private static MemberDeclarationSyntax CreateTypeDeclaration(
        INamedTypeSymbol type,
        HashSet<ISymbol> selectedSymbols)
    {
        MemberDeclarationSyntax declaration = type.TypeKind switch
        {
            TypeKind.Enum => CreateEnum(type, selectedSymbols),
            TypeKind.Delegate => CreateDelegate(type),
            TypeKind.Class when IsRecord(type) => CreateRecord(type, selectedSymbols, false),
            TypeKind.Struct when IsRecord(type) => CreateRecord(type, selectedSymbols, true),
            TypeKind.Interface => CreateTypeBody(
                SyntaxFactory.InterfaceDeclaration(Identifier(type.Name)),
                type,
                selectedSymbols),
            TypeKind.Struct => CreateTypeBody(
                SyntaxFactory.StructDeclaration(Identifier(type.Name)),
                type,
                selectedSymbols),
            TypeKind.Class => CreateTypeBody(
                SyntaxFactory.ClassDeclaration(Identifier(type.Name)),
                type,
                selectedSymbols),
            _ => throw Unsupported(type, "type kind")
        };
        return AddPreservedAttributes(declaration, type);
    }

    private static TypeDeclarationSyntax CreateTypeBody<TDeclaration>(
        TDeclaration declaration,
        INamedTypeSymbol type,
        HashSet<ISymbol> selectedSymbols)
        where TDeclaration : TypeDeclarationSyntax
    {
        var modifiers = CreateTypeModifiers(type);
        declaration = (TDeclaration)declaration
            .WithModifiers(modifiers)
            .WithTypeParameterList(CreateTypeParameterList(type.TypeParameters))
            .WithConstraintClauses(CreateConstraintClauses(type.TypeParameters));

        if (type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface)
        {
            List<BaseTypeSyntax> bases = [];
            if (type.TypeKind is TypeKind.Class
                && type.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
            {
                bases.Add(SyntaxFactory.SimpleBaseType(ParseType(baseType)));
            }

            if (type.TypeKind is not TypeKind.Interface
                || type.Interfaces.Length > 0)
            {
                bases.AddRange(type.Interfaces.Select(i => SyntaxFactory.SimpleBaseType(ParseType(i))));
            }


            if (bases.Count > 0)
            {
                declaration = (TDeclaration)declaration.WithBaseList(
                    SyntaxFactory.BaseList(SyntaxFactory.SeparatedList(bases)));
            }
        }

        var members = selectedSymbols
            .Where(member => SymbolEqualityComparer.Default.Equals(member.ContainingType, type))
            .OrderBy(MemberOrder)
            .ThenBy(member => member.MetadataName, StringComparer.Ordinal)
            .Select(CreateMember)
            .Where(member => member is not null)
            .Cast<MemberDeclarationSyntax>()
            .ToList();

        foreach (var nested in type.GetTypeMembers()
            .Where(selectedSymbols.Contains)
            .OrderBy(n => n.Name, StringComparer.Ordinal))
        {
            members.Add(CreateTypeDeclaration(nested, selectedSymbols));
        }


        return declaration.WithMembers(SyntaxFactory.List(members));
    }

    private static RecordDeclarationSyntax CreateRecord(
        INamedTypeSymbol type,
        HashSet<ISymbol> selectedSymbols,
        bool isStruct)
    {
        var declaration = (RecordDeclarationSyntax)(SyntaxFactory.ParseMemberDeclaration("record __RecordPlaceholder { }")
            ?? throw new InvalidOperationException("Unable to create record declaration syntax."));
        declaration = declaration.WithIdentifier(Identifier(type.Name))
            .WithClassOrStructKeyword(isStruct ? SyntaxFactory.Token(SyntaxKind.StructKeyword) : default)
            .WithModifiers(CreateTypeModifiers(type))
            .WithTypeParameterList(CreateTypeParameterList(type.TypeParameters))
            .WithConstraintClauses(CreateConstraintClauses(type.TypeParameters));
        if (type.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
        {
            List<BaseTypeSyntax> bases = [SyntaxFactory.SimpleBaseType(ParseType(baseType))];
            bases.AddRange(type.Interfaces
                .Select(i => SyntaxFactory.SimpleBaseType(ParseType(i))));
            declaration = declaration.WithBaseList(SyntaxFactory.BaseList(SyntaxFactory.SeparatedList(bases)));
        }
        else if (type.Interfaces.Length > 0)
        {
            declaration = declaration.WithBaseList(SyntaxFactory.BaseList(SyntaxFactory.SeparatedList(
                type.Interfaces.Select(i => (BaseTypeSyntax)SyntaxFactory.SimpleBaseType(ParseType(i))))));
        }

        var members = selectedSymbols
            .Where(member => SymbolEqualityComparer.Default.Equals(member.ContainingType, type))
            .OrderBy(MemberOrder)
            .ThenBy(member => member.MetadataName, StringComparer.Ordinal)
            .Select(CreateMember)
            .Where(member => member is not null)
            .Cast<MemberDeclarationSyntax>()
            .ToList();
        foreach (var nested in type.GetTypeMembers()
            .Where(selectedSymbols.Contains)
            .OrderBy(n => n.Name, StringComparer.Ordinal))
        {
            members.Add(CreateTypeDeclaration(nested, selectedSymbols));
        }


        return declaration
            .WithMembers(SyntaxFactory.List(members));
    }

    private static EnumDeclarationSyntax CreateEnum(INamedTypeSymbol type, HashSet<ISymbol> selectedSymbols)
    {
        var declaration = SyntaxFactory.EnumDeclaration(Identifier(type.Name))
            .WithModifiers(CreateAccessibilityModifiers(type));
        if (type.EnumUnderlyingType is { SpecialType: not SpecialType.System_Int32 } underlying)
        {
            declaration = declaration.WithBaseList(SyntaxFactory.BaseList(
                SyntaxFactory.SingletonSeparatedList<BaseTypeSyntax>(SyntaxFactory.SimpleBaseType(ParseType(underlying)))));
        }


        var fields = selectedSymbols
            .OfType<IFieldSymbol>()
            .Where(field => SymbolEqualityComparer.Default.Equals(field.ContainingType, type)
                && field.HasConstantValue)
            .OrderBy(field => field.Name, StringComparer.Ordinal)
            .Select(field => SyntaxFactory.EnumMemberDeclaration(Identifier(field.Name))
                .WithEqualsValue(SyntaxFactory.EqualsValueClause(
                    ConstantExpression(field.ConstantValue, type.EnumUnderlyingType!))));
        return declaration
            .WithMembers(SyntaxFactory.SeparatedList(fields));
    }

    private static DelegateDeclarationSyntax CreateDelegate(INamedTypeSymbol type)
    {
        var invoke = type.DelegateInvokeMethod ?? throw Unsupported(type, "delegate invoke signature");
        return SyntaxFactory.DelegateDeclaration(ParseType(invoke.ReturnType), Identifier(type.Name))
            .WithModifiers(CreateAccessibilityModifiers(type))
            .WithTypeParameterList(CreateTypeParameterList(type.TypeParameters))
            .WithParameterList(CreateParameterList(invoke.Parameters))
            .WithConstraintClauses(CreateConstraintClauses(type.TypeParameters));
    }

    private static MemberDeclarationSyntax? CreateMember(ISymbol symbol)
    {
        var declaration = symbol switch
        {
            IMethodSymbol method => CreateMethodLike(method),
            IPropertySymbol property => CreateProperty(property),
            IFieldSymbol field when !field.IsImplicitlyDeclared => CreateField(field),
            IEventSymbol @event => CreateEvent(@event),
            INamedTypeSymbol => null, // Nested types are emitted recursively from their containing type.
            _ => throw Unsupported(symbol, "member kind")
        };
        return declaration is null
            ? null
            : AddPreservedAttributes(declaration, symbol);
    }

    private static MemberDeclarationSyntax? CreateMethodLike(IMethodSymbol method)
    {
        return method.MethodKind switch
        {
            MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove or
                MethodKind.DelegateInvoke => null,
            MethodKind.Constructor => CreateConstructor(method),
            MethodKind.StaticConstructor => SyntaxFactory.ConstructorDeclaration(Identifier(method.ContainingType.Name))
                .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.StaticKeyword)))
                .WithBody(SyntaxFactory.Block()),
            MethodKind.Destructor => SyntaxFactory.DestructorDeclaration(Identifier(method.ContainingType.Name))
                .WithBody(SyntaxFactory.Block()),
            MethodKind.Ordinary => CreateOrdinaryMethod(method),
            MethodKind.UserDefinedOperator => CreateOperator(method),
            MethodKind.Conversion => CreateConversion(method),
            _ => throw Unsupported(method, "method kind")
        };
    }

    private static ConstructorDeclarationSyntax CreateConstructor(IMethodSymbol method)
    {
        var declaration = SyntaxFactory.ConstructorDeclaration(Identifier(method.ContainingType.Name))
            .WithModifiers(CreateMethodModifiers(method))
            .WithParameterList(CreateParameterList(method.Parameters));
        if (method.ContainingType.TypeKind is TypeKind.Struct
            && method.Parameters.Length is 0)
        {
            return declaration.WithBody(SyntaxFactory.Block());
        }


        if (method.IsExtern
            || IsAbstractInterfaceMember(method))
        {

            return declaration.WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
        }


        return declaration.WithBody(SyntaxFactory.Block());
    }

    private static MethodDeclarationSyntax CreateOrdinaryMethod(IMethodSymbol method)
    {
        var modifiers = CreateMethodModifiers(method);
        var explicitInterface = method.ExplicitInterfaceImplementations.FirstOrDefault();
        var methodName = explicitInterface is null
            ? Identifier(method.Name)
            : Identifier(explicitInterface.Name);
        var declaration = SyntaxFactory.MethodDeclaration(CreateReturnType(method), methodName)
            .WithModifiers(modifiers)
            .WithTypeParameterList(CreateTypeParameterList(method.TypeParameters))
            .WithParameterList(CreateParameterList(method.Parameters))
            .WithConstraintClauses(CreateConstraintClauses(method.TypeParameters));
        if (explicitInterface is not null)
        {
            declaration = declaration.WithExplicitInterfaceSpecifier(
                SyntaxFactory.ExplicitInterfaceSpecifier(ParseName(explicitInterface.ContainingType)));
        }


        if (IsSemicolonMember(method))
            return declaration.WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
        return declaration.WithBody(SyntaxFactory.Block(SyntaxFactory.ThrowStatement(
            SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))));
    }

    private static OperatorDeclarationSyntax CreateOperator(IMethodSymbol method)
    {
        var tokenKind = OperatorToken(method.MetadataName);
        var declaration = SyntaxFactory.OperatorDeclaration(CreateReturnType(method), SyntaxFactory.Token(tokenKind))
            .WithModifiers(CreateMethodModifiers(method))
            .WithParameterList(CreateParameterList(method.Parameters));
        if (IsSemicolonMember(method))
            return declaration.WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
        return declaration.WithBody(SyntaxFactory.Block(SyntaxFactory.ThrowStatement(
            SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))));
    }

    private static ConversionOperatorDeclarationSyntax CreateConversion(IMethodSymbol method)
    {
        var kind = method.Name is "op_Implicit" ? SyntaxKind.ImplicitKeyword : SyntaxKind.ExplicitKeyword;
        var declaration = SyntaxFactory.ConversionOperatorDeclaration(
                SyntaxFactory.Token(kind), ParseType(method.ReturnType))
            .WithModifiers(CreateMethodModifiers(method))
            .WithParameterList(CreateParameterList(method.Parameters));
        if (IsSemicolonMember(method))
            return declaration.WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
        return declaration.WithBody(SyntaxFactory.Block(SyntaxFactory.ThrowStatement(
            SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))));
    }

    private static MemberDeclarationSyntax CreateProperty(IPropertySymbol property)
    {
        var explicitInterface = property.ExplicitInterfaceImplementations.FirstOrDefault();
        string memberName = explicitInterface is null ? property.Name : explicitInterface.Name;
        var propertyType = CreatePropertyType(property);
        var declaration = SyntaxFactory.PropertyDeclaration(propertyType, Identifier(memberName))
            .WithModifiers(CreatePropertyModifiers(property));
        if (explicitInterface is not null)
        {
            declaration = declaration.WithExplicitInterfaceSpecifier(
                SyntaxFactory.ExplicitInterfaceSpecifier(ParseName(explicitInterface.ContainingType)));
        }


        List<AccessorDeclarationSyntax> accessors = [];
        if (property.GetMethod is not null)
            accessors.Add(CreateAccessor(SyntaxKind.GetAccessorDeclaration, property.GetMethod, property));
        if (property.SetMethod is not null)
        {
            accessors.Add(CreateAccessor(property.SetMethod.IsInitOnly ? SyntaxKind.InitAccessorDeclaration : SyntaxKind.SetAccessorDeclaration,
                property.SetMethod, property));
        }


        declaration = declaration.WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.List(accessors)));

        if (property.IsIndexer)
        {

            return SyntaxFactory.IndexerDeclaration(propertyType)
                .WithModifiers(CreatePropertyModifiers(property))
                .WithExplicitInterfaceSpecifier(explicitInterface is null ? null :
                    SyntaxFactory.ExplicitInterfaceSpecifier(ParseName(explicitInterface.ContainingType)))
                .WithParameterList(SyntaxFactory.BracketedParameterList(
                    SyntaxFactory.SeparatedList(property.Parameters.Select(CreateParameter))))
                .WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.List(accessors)));
        }


        return declaration;
    }

    private static FieldDeclarationSyntax CreateField(IFieldSymbol field)
    {
        var declarator = SyntaxFactory.VariableDeclarator(Identifier(field.Name));
        if (field.IsFixedSizeBuffer)
        {
            declarator = declarator.WithArgumentList(SyntaxFactory.BracketedArgumentList(
                SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(
                    SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression,
                        SyntaxFactory.Literal(field.FixedSize))))));
        }


        if (field.HasConstantValue)
            declarator = declarator.WithInitializer(SyntaxFactory.EqualsValueClause(ConstantExpression(field.ConstantValue, field.Type)));
        return SyntaxFactory.FieldDeclaration(SyntaxFactory.VariableDeclaration(ParseType(field.Type))
                .WithVariables(SyntaxFactory.SingletonSeparatedList(declarator)))
            .WithModifiers(CreateFieldModifiers(field));
    }

    private static EventDeclarationSyntax CreateEvent(IEventSymbol @event)
    {
        var explicitInterface = @event.ExplicitInterfaceImplementations.FirstOrDefault();
        if (@event.AddMethod is null
            || @event.RemoveMethod is null)
        {

            throw Unsupported(@event, "event accessors");
        }


        string eventName = explicitInterface is null ? @event.Name : explicitInterface.Name;
        var declaration = SyntaxFactory.EventDeclaration(ParseType(@event.Type), Identifier(eventName))
            .WithModifiers(CreateEventModifiers(@event))
            .WithAccessorList(SyntaxFactory.AccessorList(SyntaxFactory.List(
            [
                CreateAccessor(SyntaxKind.AddAccessorDeclaration, @event.AddMethod, @event),
                CreateAccessor(SyntaxKind.RemoveAccessorDeclaration, @event.RemoveMethod, @event)
            ])));
        if (explicitInterface is not null)
        {
            declaration = declaration.WithExplicitInterfaceSpecifier(
                SyntaxFactory.ExplicitInterfaceSpecifier(ParseName(explicitInterface.ContainingType)));
        }


        return declaration;
    }

    private static AccessorDeclarationSyntax CreateAccessor(SyntaxKind kind, IMethodSymbol method, ISymbol owner)
    {
        var modifiers = method.DeclaredAccessibility == owner.DeclaredAccessibility
                        || method.DeclaredAccessibility is Accessibility.NotApplicable
                        || owner is IMethodSymbol
            ? default
            : CreateAccessibilityModifiers(method);
        var accessor = SyntaxFactory.AccessorDeclaration(kind)
            .WithModifiers(modifiers);
        if (IsSemicolonMember(method))
            return accessor.WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
        return accessor.WithBody(SyntaxFactory.Block(SyntaxFactory.ThrowStatement(
            SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))));
    }

    private static ParameterListSyntax CreateParameterList(
        System.Collections.Immutable.ImmutableArray<IParameterSymbol> parameters) =>
        SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(parameters
            .Select(CreateParameter)));

    private static ParameterSyntax CreateParameter(IParameterSymbol parameter)
    {
        var result = SyntaxFactory.Parameter(Identifier(parameter.Name))
            .WithType(ParseType(parameter.Type))
            .WithModifiers(CreateParameterModifiers(parameter))
            .WithAttributeLists(CreateAttributeLists(parameter));
        if (parameter.IsOptional
            && !parameter.HasExplicitDefaultValue
            && !parameter.GetAttributes()
                .Any(attribute => attribute.AttributeClass?.ToDisplayString() is "System.Runtime.InteropServices.OptionalAttribute"))
        {
            var optionalAttribute = SyntaxFactory.Attribute(
                SyntaxFactory.ParseName("global::System.Runtime.InteropServices.OptionalAttribute"));
            result = result.AddAttributeLists(SyntaxFactory.AttributeList(
                SyntaxFactory.SingletonSeparatedList(optionalAttribute)));
        }
        if (parameter.HasExplicitDefaultValue)
        {
            result = result.WithDefault(SyntaxFactory.EqualsValueClause(
                ConstantExpression(parameter.ExplicitDefaultValue, parameter.Type)));
        }


        return result;
    }

    private static TypeSyntax CreateReturnType(IMethodSymbol method)
    {
        var type = ParseType(method.ReturnType);
        if (method.RefKind is RefKind.None)
            return type;
        bool readOnly = method.RefKind is RefKind.RefReadOnly
            || method.ReturnsByRefReadonly;
        return SyntaxFactory.RefType(type)
            .WithReadOnlyKeyword(readOnly
                ? SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword)
                : default);
    }

    private static TypeSyntax CreatePropertyType(IPropertySymbol property)
    {
        if (property.RefKind is RefKind.None)
            return ParseType(property.Type);
        return SyntaxFactory.RefType(ParseType(property.Type))
            .WithReadOnlyKeyword(property.RefKind is RefKind.RefReadOnly
                ? SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword)
                : default);
    }

    private static TypeParameterListSyntax? CreateTypeParameterList(
        System.Collections.Immutable.ImmutableArray<ITypeParameterSymbol> parameters)
    {
        if (parameters.Length is 0)
            return null;
        return SyntaxFactory.TypeParameterList(SyntaxFactory.SeparatedList(parameters
            .Select(parameter =>
        {
            var syntax = SyntaxFactory.TypeParameter(Identifier(parameter.Name));
            if (parameter.Variance is VarianceKind.In)
                syntax = syntax.WithVarianceKeyword(SyntaxFactory.Token(SyntaxKind.InKeyword));
            else if (parameter.Variance is VarianceKind.Out)
                syntax = syntax.WithVarianceKeyword(SyntaxFactory.Token(SyntaxKind.OutKeyword));
            return syntax;
        })));
    }

    private static SyntaxList<TypeParameterConstraintClauseSyntax> CreateConstraintClauses(
        System.Collections.Immutable.ImmutableArray<ITypeParameterSymbol> parameters)
    {
        return SyntaxFactory.List(parameters
            .Where(HasConstraints)
            .Select(parameter =>
        {
            List<TypeParameterConstraintSyntax> constraints = [];
            if (parameter.HasUnmanagedTypeConstraint)
            {
                constraints.Add(ParseConstraint("unmanaged"));
            }

            else if (parameter.HasValueTypeConstraint)
            {
                constraints.Add(SyntaxFactory.ClassOrStructConstraint(SyntaxKind.StructConstraint));
            }

            else if (parameter.HasReferenceTypeConstraint)
            {
                constraints.Add(parameter.ReferenceTypeConstraintNullableAnnotation is NullableAnnotation.Annotated
                    ? ParseConstraint("class?")
                    : SyntaxFactory.ClassOrStructConstraint(SyntaxKind.ClassConstraint));
            }


            if (parameter.HasNotNullConstraint)
                constraints.Add(ParseConstraint("notnull"));
            foreach (var constraint in parameter.ConstraintTypes)
                constraints.Add(SyntaxFactory.TypeConstraint(ParseType(constraint)));
            if (parameter.HasConstructorConstraint)
                constraints.Add(SyntaxFactory.ConstructorConstraint());
            return SyntaxFactory.TypeParameterConstraintClause(SyntaxFactory.IdentifierName(Identifier(parameter.Name)))
                .WithConstraints(SyntaxFactory.SeparatedList(constraints));
        }));
    }

    private static bool HasConstraints(ITypeParameterSymbol p) =>
        p.HasConstructorConstraint
            || p.HasReferenceTypeConstraint
            || p.HasValueTypeConstraint
            || p.HasUnmanagedTypeConstraint
            || p.HasNotNullConstraint
            || p.ConstraintTypes.Length > 0;

    private static SyntaxTokenList CreateTypeModifiers(INamedTypeSymbol type)
    {
        var result = CreateAccessibilityModifiers(type);
        var modifiers = result.ToList();
        if (type.IsStatic)
        {
            modifiers.Add(SyntaxFactory.Token(SyntaxKind.StaticKeyword));
        }

        else if (type.IsAbstract
            && type.TypeKind is TypeKind.Class)
        {
            modifiers.Add(SyntaxFactory.Token(SyntaxKind.AbstractKeyword));
        }

        else if (type.IsSealed
            && type.TypeKind is TypeKind.Class)
        {
            modifiers.Add(SyntaxFactory.Token(SyntaxKind.SealedKeyword));
        }


        if (type.IsReadOnly
            && type.TypeKind is TypeKind.Struct)
        {
            modifiers.Add(SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword));
        }


        if (type.IsRefLikeType) modifiers.Add(SyntaxFactory.Token(SyntaxKind.RefKeyword));
        if (RequiresUnsafe(type)) modifiers.Add(SyntaxFactory.Token(SyntaxKind.UnsafeKeyword));
        return SyntaxFactory.TokenList(modifiers);
    }

    private static bool RequiresUnsafe(INamedTypeSymbol type) => type
        .GetMembers()
        .Any(member => member switch
        {
            IFieldSymbol field => field.IsFixedSizeBuffer
                || ContainsPointer(field.Type),
            IMethodSymbol method => ContainsPointer(method.ReturnType)
                || method.Parameters.Any(parameter => ContainsPointer(parameter.Type)),
            IPropertySymbol property => ContainsPointer(property.Type)
                || property.Parameters.Any(parameter => ContainsPointer(parameter.Type)),
            IEventSymbol @event => ContainsPointer(@event.Type),
            _ => false
        });

    private static SyntaxTokenList CreateMethodModifiers(IMethodSymbol method)
    {
        if (method.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor)
            return method.MethodKind is MethodKind.StaticConstructor ? default : CreateAccessibilityModifiers(method);
        var tokens = (method.ExplicitInterfaceImplementations.Length is 0
            ? CreateAccessibilityModifiers(method)
            : default)
            .ToList();
        if (method.IsStatic) tokens.Add(SyntaxFactory.Token(SyntaxKind.StaticKeyword));
        if (method.IsExtern) tokens.Add(SyntaxFactory.Token(SyntaxKind.ExternKeyword));
        if (IsUnsafe(method)) tokens.Add(SyntaxFactory.Token(SyntaxKind.UnsafeKeyword));
        if (method.IsAbstract)
        {
            tokens.Add(SyntaxFactory.Token(SyntaxKind.AbstractKeyword));
        }
        else if (method.IsOverride)
        {
            tokens.Add(SyntaxFactory.Token(SyntaxKind.OverrideKeyword));
            if (method.IsSealed) tokens.Add(SyntaxFactory.Token(SyntaxKind.SealedKeyword));
        }
        else if (method.IsVirtual)
        {
            tokens.Add(SyntaxFactory.Token(SyntaxKind.VirtualKeyword));
        }


        return SyntaxFactory.TokenList(tokens);
    }

    private static SyntaxTokenList CreatePropertyModifiers(IPropertySymbol property)
    {
        var accessor = property.GetMethod ?? property.SetMethod;
        var tokens = (property.ExplicitInterfaceImplementations.Length is 0
            ? CreateAccessibilityModifiers(property)
            : default)
            .ToList();
        if (property.IsStatic) tokens.Add(SyntaxFactory.Token(SyntaxKind.StaticKeyword));
        if (accessor?.IsAbstract is true)
        {
            tokens.Add(SyntaxFactory.Token(SyntaxKind.AbstractKeyword));
        }

        else if (accessor?.IsOverride is true)
        {
            tokens.Add(SyntaxFactory.Token(SyntaxKind.OverrideKeyword));
            if (accessor.IsSealed) tokens.Add(SyntaxFactory.Token(SyntaxKind.SealedKeyword));
        }
        else if (accessor?.IsVirtual is true)
        {
            tokens.Add(SyntaxFactory.Token(SyntaxKind.VirtualKeyword));
        }


        if (property.IsRequired) tokens.Add(SyntaxFactory.Token(SyntaxKind.RequiredKeyword));
        return SyntaxFactory.TokenList(tokens);
    }

    private static SyntaxTokenList CreateFieldModifiers(IFieldSymbol field)
    {
        var tokens = CreateAccessibilityModifiers(field)
            .ToList();
        if (field.IsConst)
        {
            tokens.Add(SyntaxFactory.Token(SyntaxKind.ConstKeyword));
        }

        else
        {
            if (field.IsStatic) tokens.Add(SyntaxFactory.Token(SyntaxKind.StaticKeyword));
            if (field.IsReadOnly) tokens.Add(SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword));
            if (field.IsVolatile) tokens.Add(SyntaxFactory.Token(SyntaxKind.VolatileKeyword));
            if (field.IsFixedSizeBuffer) tokens.Add(SyntaxFactory.Token(SyntaxKind.FixedKeyword));
        }
        return SyntaxFactory.TokenList(tokens);
    }

    private static SyntaxTokenList CreateEventModifiers(IEventSymbol @event)
    {
        var tokens = (@event.ExplicitInterfaceImplementations.Length is 0
            ? CreateAccessibilityModifiers(@event)
            : default)
            .ToList();
        if (@event.IsStatic) tokens.Add(SyntaxFactory.Token(SyntaxKind.StaticKeyword));
        return SyntaxFactory.TokenList(tokens);
    }

    private static SyntaxTokenList CreateAccessibilityModifiers(ISymbol symbol)
    {
        var tokens = symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => [SyntaxKind.PublicKeyword],
            Accessibility.Protected => [SyntaxKind.ProtectedKeyword],
            Accessibility.Internal => [SyntaxKind.InternalKeyword],
            Accessibility.ProtectedOrInternal => [SyntaxKind.ProtectedKeyword, SyntaxKind.InternalKeyword],
            Accessibility.ProtectedAndInternal => [SyntaxKind.PrivateKeyword, SyntaxKind.ProtectedKeyword],
            Accessibility.Private when symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } => [SyntaxKind.PrivateKeyword],
            Accessibility.Private => [SyntaxKind.PrivateKeyword],
            _ => Array.Empty<SyntaxKind>()
        };
        return SyntaxFactory.TokenList(tokens.Select(SyntaxFactory.Token));
    }

    private static SyntaxTokenList CreateParameterModifiers(IParameterSymbol parameter)
    {
        List<SyntaxKind> tokens = [];
        if (parameter.ScopedKind is not ScopedKind.None) tokens.Add(SyntaxKind.ScopedKeyword);
        if (parameter.RefKind is RefKind.Ref or RefKind.Out or RefKind.In or RefKind.RefReadOnlyParameter)
        {
            tokens.Add(parameter.RefKind switch
            {
                RefKind.Ref => SyntaxKind.RefKeyword,
                RefKind.Out => SyntaxKind.OutKeyword,
                RefKind.In => SyntaxKind.InKeyword,
                _ => SyntaxKind.RefKeyword
            });
        }


        if (parameter.RefKind is RefKind.RefReadOnlyParameter) tokens.Add(SyntaxKind.ReadOnlyKeyword);
        if (parameter.IsParams) tokens.Add(SyntaxKind.ParamsKeyword);
        return SyntaxFactory.TokenList(tokens.Select(SyntaxFactory.Token));
    }

    private static bool IsSemicolonMember(IMethodSymbol method) =>
        method.IsAbstract
            || method.IsExtern
            || method.ContainingType.TypeKind is TypeKind.Interface;

    private static bool IsAbstractInterfaceMember(IMethodSymbol method) =>
        method.ContainingType.TypeKind is TypeKind.Interface;

    private static bool IsRecord(INamedTypeSymbol type) =>
        type.IsRecord;

    private static bool IsSourceRepresentableSymbol(ISymbol symbol)
    {
        for (var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
             type is not null;
             type = type.ContainingType)
        {
            string expectedMetadataName = type.Arity is 0
                ? type.Name
                : $"{type.Name}`{type.Arity}";
            if (!StringComparer.Ordinal.Equals(type.MetadataName, expectedMetadataName))
                return false;
        }
        return true;
    }

    private static MemberDeclarationSyntax AddPreservedAttributes(
        MemberDeclarationSyntax declaration,
        ISymbol symbol) =>
        declaration.WithAttributeLists(CreateAttributeLists(symbol));

    private static SyntaxList<AttributeListSyntax> CreateAttributeLists(ISymbol symbol)
    {
        var attributes = symbol
            .GetAttributes()
            .Where(attribute => attribute.AttributeClass is { } type
                && PreservedAttributes.Contains(type.ToDisplayString()))
            .Select(CreateAttribute)
            .ToArray();
        return attributes.Length is 0
            ? default
            : SyntaxFactory.SingletonList(SyntaxFactory.AttributeList(SyntaxFactory.SeparatedList(attributes)));
    }

    private static AttributeSyntax CreateAttribute(AttributeData data)
    {
        var type = data.AttributeClass ?? throw new InvalidOperationException("An attribute has no resolved type.");
        List<AttributeArgumentSyntax> arguments = [];
        arguments.AddRange(data.ConstructorArguments
            .Select(argument => SyntaxFactory.AttributeArgument(CreateAttributeConstant(argument))));
        arguments.AddRange(data.NamedArguments
            .Select(pair => SyntaxFactory.AttributeArgument(CreateAttributeConstant(pair.Value))
                .WithNameEquals(SyntaxFactory.NameEquals(SyntaxFactory.IdentifierName(Identifier(pair.Key))))));
        var attribute = SyntaxFactory.Attribute(ParseName(type));
        return arguments.Count is 0
            ? attribute
            : attribute
                .WithArgumentList(SyntaxFactory.AttributeArgumentList(SyntaxFactory.SeparatedList(arguments)));
    }

    private static ExpressionSyntax CreateAttributeConstant(TypedConstant value)
    {
        if (value.Kind is TypedConstantKind.Array)
        {
            var elementType = value.Type is IArrayTypeSymbol arrayType
                ? ParseType(arrayType.ElementType)
                : SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword));
            return SyntaxFactory.ArrayCreationExpression(
                SyntaxFactory.ArrayType(elementType)
                    .WithRankSpecifiers(SyntaxFactory.SingletonList(
                        SyntaxFactory.ArrayRankSpecifier(SyntaxFactory.SingletonSeparatedList<ExpressionSyntax>(
                            SyntaxFactory.OmittedArraySizeExpression())))))
                .WithInitializer(SyntaxFactory.InitializerExpression(SyntaxKind.ArrayInitializerExpression,
                    SyntaxFactory.SeparatedList(value.Values
                        .Select(CreateAttributeConstant))));
        }
        if (value.Kind is TypedConstantKind.Type
            && value.Value is ITypeSymbol typeValue)
        {
            return SyntaxFactory.TypeOfExpression(ParseType(typeValue));
        }


        if (value.Type is null)
            return ConstantExpression(value.Value, null!);
        if (value.Type.TypeKind is TypeKind.Enum)
        {

            return SyntaxFactory.CastExpression(ParseType(value.Type),
                ConstantExpression(value.Value, ((INamedTypeSymbol)value.Type).EnumUnderlyingType!));
        }


        return ConstantExpression(value.Value, value.Type);
    }

    private static TypeSyntax ParseType(ITypeSymbol type) =>
        type.SpecialType is SpecialType.System_Void
            ? SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.VoidKeyword))
            : SyntaxFactory.ParseTypeName(type.ToDisplayString(TypeFormat));

    private static NameSyntax ParseName(INamedTypeSymbol type) =>
        SyntaxFactory.ParseName(type.ToDisplayString(TypeFormat));

    private static TypeParameterConstraintSyntax ParseConstraint(string constraint)
    {
        var parsed = SyntaxFactory.ParseCompilationUnit($"class C<T> where T : {constraint} {{ }}")
            .DescendantNodes()
            .OfType<TypeParameterConstraintClauseSyntax>()
            .SingleOrDefault();
        return parsed?.Constraints.SingleOrDefault()
            ?? throw new InvalidOperationException($"Unable to create the '{constraint}' generic constraint syntax.");
    }

    private static bool IsUnsafe(IMethodSymbol method) =>
        ContainsPointer(method.ReturnType)
            || method.Parameters.Any(parameter => ContainsPointer(parameter.Type));

    private static bool ContainsPointer(ITypeSymbol type) => type switch
    {
        IPointerTypeSymbol => true,
        IArrayTypeSymbol array => ContainsPointer(array.ElementType),
        IFunctionPointerTypeSymbol => true,
        INamedTypeSymbol named => named.TypeArguments.Any(ContainsPointer),
        _ => false
    };

    private static SyntaxToken Identifier(string name) =>
        SyntaxFactory.Identifier(
            default,
            SyntaxKind.IdentifierToken,
            SyntaxFacts.GetKeywordKind(name) is SyntaxKind.None ? name : "@" + name,
            name,
            default);

    private static ExpressionSyntax ConstantExpression(object? value, ITypeSymbol type)
    {
        if (value is null) return SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression);
        if (type.TypeKind is TypeKind.Enum)
        {

            return SyntaxFactory.CastExpression(ParseType(type), SyntaxFactory.LiteralExpression(
                SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(Convert.ToInt64(value, CultureInfo.InvariantCulture))));
        }


        return value switch
        {
            bool b => SyntaxFactory.LiteralExpression(b ? SyntaxKind.TrueLiteralExpression : SyntaxKind.FalseLiteralExpression),
            string s => SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(s)),
            char c => SyntaxFactory.LiteralExpression(SyntaxKind.CharacterLiteralExpression, SyntaxFactory.Literal(c)),
            float f => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(f)),
            double d => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(d)),
            decimal m => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(m)),
            ulong ul => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(ul)),
            long l => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(l)),
            uint ui => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(ui)),
            _ => SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression,
                SyntaxFactory.Literal(Convert.ToInt32(value, CultureInfo.InvariantCulture)))
        };
    }

    private static SyntaxKind OperatorToken(string metadataName) => metadataName switch
    {
        "op_Addition" => SyntaxKind.PlusToken,
        "op_Subtraction" => SyntaxKind.MinusToken,
        "op_Multiply" => SyntaxKind.AsteriskToken,
        "op_Division" => SyntaxKind.SlashToken,
        "op_Modulus" => SyntaxKind.PercentToken,
        "op_BitwiseAnd" => SyntaxKind.AmpersandToken,
        "op_BitwiseOr" => SyntaxKind.BarToken,
        "op_ExclusiveOr" => SyntaxKind.CaretToken,
        "op_LeftShift" => SyntaxKind.LessThanLessThanToken,
        "op_RightShift" => SyntaxKind.GreaterThanGreaterThanToken,
        "op_UnsignedRightShift" => SyntaxKind.GreaterThanGreaterThanGreaterThanToken,
        "op_Equality" => SyntaxKind.EqualsEqualsToken,
        "op_Inequality" => SyntaxKind.ExclamationEqualsToken,
        "op_LessThan" => SyntaxKind.LessThanToken,
        "op_GreaterThan" => SyntaxKind.GreaterThanToken,
        "op_LessThanOrEqual" => SyntaxKind.LessThanEqualsToken,
        "op_GreaterThanOrEqual" => SyntaxKind.GreaterThanEqualsToken,
        "op_Increment" => SyntaxKind.PlusPlusToken,
        "op_Decrement" => SyntaxKind.MinusMinusToken,
        "op_UnaryNegation" => SyntaxKind.MinusToken,
        "op_LogicalNot" => SyntaxKind.ExclamationToken,
        "op_OnesComplement" => SyntaxKind.TildeToken,
        "op_True" => SyntaxKind.TrueKeyword,
        "op_False" => SyntaxKind.FalseKeyword,
        "op_UnaryPlus" => SyntaxKind.PlusToken,
        _ => throw new NotSupportedException($"Unsupported operator '{metadataName}'.")
    };

    private static int MemberOrder(ISymbol symbol) => symbol switch
    {
        IFieldSymbol => 0,
        IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => 1,
        IPropertySymbol => 2,
        IEventSymbol => 3,
        IMethodSymbol => 4,
        _ => 5
    };

    private static NotSupportedException Unsupported(ISymbol symbol, string feature) =>
        new($"Cannot emit {feature} for symbol '{symbol.ToDisplayString()}'.");
}
