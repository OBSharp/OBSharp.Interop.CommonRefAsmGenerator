using Microsoft.CodeAnalysis;

namespace OBSharp.Interop.CommonRefAsmGenerator;

public static class ApiSignature
{
    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    public static string Create(ISymbol symbol)
    {
        var parts = new List<string>
        {
            symbol.Kind.ToString(),
            symbol.MetadataName,
            symbol.DeclaredAccessibility.ToString(),
            symbol.IsStatic.ToString(),
            symbol.IsAbstract.ToString(),
            symbol.IsVirtual.ToString(),
            symbol.IsSealed.ToString()
        };

        switch (symbol)
        {
            case INamedTypeSymbol type:
                parts.Add(type.TypeKind.ToString());
                parts.Add(type.IsReadOnly.ToString());
                parts.Add(type.IsRefLikeType.ToString());
                parts.Add(type.IsRecord.ToString());
                parts.Add(TypeName(type.BaseType));
                parts.Add(string.Join("|", type.Interfaces.Select(TypeName).Order(StringComparer.Ordinal)));
                AddTypeParameters(parts, type.TypeParameters);
                if (type.TypeKind == TypeKind.Enum)
                    parts.Add(TypeName(type.EnumUnderlyingType));
                if (type.TypeKind == TypeKind.Delegate && type.DelegateInvokeMethod is { } invoke)
                    parts.Add(MethodSignature(invoke));
                break;
            case IMethodSymbol method:
                parts.Add(MethodSignature(method));
                break;
            case IPropertySymbol property:
                parts.Add(TypeName(property.Type));
                parts.Add(property.RefKind.ToString());
                parts.Add(property.IsIndexer.ToString());
                parts.Add(property.IsRequired.ToString());
                parts.Add(string.Join("|", property.Parameters.Select(ParameterSignature)));
                parts.Add(AccessorSignature(property.GetMethod));
                parts.Add(AccessorSignature(property.SetMethod));
                break;
            case IFieldSymbol field:
                parts.Add(TypeName(field.Type));
                parts.Add(field.IsConst.ToString());
                parts.Add(field.IsReadOnly.ToString());
                parts.Add(field.IsVolatile.ToString());
                parts.Add(field.HasConstantValue
                    ? Convert.ToString(field.ConstantValue, System.Globalization.CultureInfo.InvariantCulture) ?? "<null>"
                    : "<no-constant>");
                break;
            case IEventSymbol @event:
                parts.Add(TypeName(@event.Type));
                parts.Add(AccessorSignature(@event.AddMethod));
                parts.Add(AccessorSignature(@event.RemoveMethod));
                break;
        }

        return string.Join(";", parts);
    }

    private static string MethodSignature(IMethodSymbol method)
    {
        List<string> parts =
        [
            method.MethodKind.ToString(),
            method.Arity.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeName(method.ReturnType),
            method.RefKind.ToString(),
            method.ReturnsByRefReadonly.ToString(),
            method.IsExtensionMethod.ToString(),
            string.Join("|", method.Parameters.Select(ParameterSignature))
        ];
        AddTypeParameters(parts, method.TypeParameters);
        return string.Join(",", parts);
    }

    private static string ParameterSignature(IParameterSymbol parameter) => string.Join(":",
        parameter.RefKind,
        parameter.ScopedKind,
        TypeName(parameter.Type),
        parameter.IsParams,
        parameter.IsOptional,
        parameter.HasExplicitDefaultValue ? Convert.ToString(parameter.ExplicitDefaultValue, System.Globalization.CultureInfo.InvariantCulture) : "<no-default>");

    private static string AccessorSignature(IMethodSymbol? method) => method is null
        ? "<absent>"
        : string.Join(":", method.DeclaredAccessibility, method.IsInitOnly, method.IsAbstract, method.IsVirtual, method.IsOverride);

    private static void AddTypeParameters(List<string> parts, System.Collections.Immutable.ImmutableArray<ITypeParameterSymbol> parameters)
    {
        foreach (var parameter in parameters)
        {
            parts.Add(string.Join(":",
                parameter.Ordinal,
                parameter.Variance,
                parameter.HasReferenceTypeConstraint,
                parameter.ReferenceTypeConstraintNullableAnnotation,
                parameter.HasValueTypeConstraint,
                parameter.HasUnmanagedTypeConstraint,
                parameter.HasNotNullConstraint,
                parameter.HasConstructorConstraint,
                string.Join("|", parameter.ConstraintTypes.Select(TypeName))));
        }
    }

    private static string TypeName(ITypeSymbol? type) => type switch
    {
        null => "<null>",
        INamedTypeSymbol { IsTupleType: true } tuple => "(" + string.Join(",", tuple.TupleElements.Select(element =>
            TypeName(element.Type) + ":" + element.Name + ":" + element.NullableAnnotation)) + ")",
        _ => type.ToDisplayString(TypeFormat) + ":" + type.NullableAnnotation
    };
}
