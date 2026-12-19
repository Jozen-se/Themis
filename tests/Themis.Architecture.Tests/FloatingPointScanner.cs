using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Themis.Architecture.Tests;

/// <summary>One use of floating point in compiled code (R-MON-01, D-37): the member that holds it and what the use is.</summary>
internal sealed record FloatingPointUse(string Assembly, string Member, string Kind)
{
    public override string ToString() => $"{Assembly}: {Member}: {Kind}";
}

/// <summary>
/// R-MON-01, D-37: reads compiled assemblies with the framework's own metadata reader (System.Reflection.Metadata) and
/// reports every use of System.Single, System.Double or System.Half, and of System.Runtime.InteropServices.NFloat and
/// System.Numerics.Complex (planner, after review). It reads the compiled code, so the result does not depend on how
/// the source spells it (a cast, var, a literal that survives compilation or a call into the framework). What it
/// reports, per the guards task brief, item 1.1, as widened by the planner after review:
/// <list type="bullet">
/// <item>one of the three types in any signature: a method's return and parameters, a field, a property, an event, a
/// local variable (the method body's local signature), and a member reference such as Math.Round(double) or the
/// decimal to double conversion operator;</item>
/// <item>one of the three types in any generic instantiation, as a type specification (List&lt;double&gt;, also as a
/// base type, an interface or a constraint) or a method specification;</item>
/// <item>one of the three types as a type token in IL (typeof, array creation, boxing, casts);</item>
/// <item>the IL instructions ldc.r4, ldc.r8, conv.r4, conv.r8 and conv.r.un, and ldind, stind, ldelem and stelem in
/// their r4 and r8 forms;</item>
/// <item>a custom attribute, on any target the metadata offers, whose constructor signature holds one of the types.</item>
/// </list>
/// Known limits, which compiled code cannot show: floating point the compiler folds into a constant
/// (<c>(decimal)(1.0 / 3.0)</c> compiles to a decimal constant); arithmetic through <c>dynamic</c> over a value whose
/// type is chosen at run time (Convert.ChangeType to TypeCode.Double); and floating point values passed as custom
/// attribute arguments of type object or as named arguments, whose values are not decoded.
/// Every use is reported against the member that holds it (a type, a method, a field, a property or an event), with
/// its declaring type's full name, so an allowlist entry and a failure message both name one member.
/// </summary>
internal static class FloatingPointScanner
{
    private static readonly Dictionary<ushort, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(code => unchecked((ushort)code.Value));

    // R-MON-01: the IL instructions that load, store or convert floating point without naming its type.
    private static readonly Dictionary<ushort, string> FloatingPointInstructions = new()
    {
        [unchecked((ushort)OpCodes.Ldc_R4.Value)] = "ldc.r4",
        [unchecked((ushort)OpCodes.Ldc_R8.Value)] = "ldc.r8",
        [unchecked((ushort)OpCodes.Conv_R4.Value)] = "conv.r4",
        [unchecked((ushort)OpCodes.Conv_R8.Value)] = "conv.r8",
        [unchecked((ushort)OpCodes.Conv_R_Un.Value)] = "conv.r.un",

        // Planner, after review (2026-12-19): the indirect and element loads and stores, which carry no type token.
        [unchecked((ushort)OpCodes.Ldind_R4.Value)] = "ldind.r4",
        [unchecked((ushort)OpCodes.Ldind_R8.Value)] = "ldind.r8",
        [unchecked((ushort)OpCodes.Stind_R4.Value)] = "stind.r4",
        [unchecked((ushort)OpCodes.Stind_R8.Value)] = "stind.r8",
        [unchecked((ushort)OpCodes.Ldelem_R4.Value)] = "ldelem.r4",
        [unchecked((ushort)OpCodes.Ldelem_R8.Value)] = "ldelem.r8",
        [unchecked((ushort)OpCodes.Stelem_R4.Value)] = "stelem.r4",
        [unchecked((ushort)OpCodes.Stelem_R8.Value)] = "stelem.r8",
    };

    /// <summary>Every floating point use in the assembly at <paramref name="path"/>, in metadata order.</summary>
    /// <param name="path">The compiled assembly.</param>
    /// <param name="includeType">Which declaring types to read, by full name; null reads them all.</param>
    public static IReadOnlyList<FloatingPointUse> Scan(string path, Func<string, bool>? includeType = null)
    {
        using FileStream stream = File.OpenRead(path);
        using PEReader pe = new(stream);
        MetadataReader reader = pe.GetMetadataReader();
        string assembly = reader.GetString(reader.GetAssemblyDefinition().Name);
        FloatingPointDetector detector = new(reader);
        List<FloatingPointUse> uses = [];

        // Every metadata row a custom attribute can sit on, mapped to the member reported for it (filled per type below).
        Dictionary<EntityHandle, (string Member, string Target)> owners = [];

        foreach (TypeDefinitionHandle typeHandle in reader.TypeDefinitions)
        {
            TypeDefinition type = reader.GetTypeDefinition(typeHandle);
            string typeName = detector.TypeName(typeHandle);
            if (includeType is not null && !includeType(typeName))
            {
                continue;
            }

            void Report(string member, string kind) => uses.Add(new FloatingPointUse(assembly, member, kind));

            if (!type.BaseType.IsNil && detector.InToken(type.BaseType))
            {
                Report(typeName, $"base type {detector.TokenName(type.BaseType)}");
            }

            foreach (InterfaceImplementationHandle implementation in type.GetInterfaceImplementations())
            {
                EntityHandle contract = reader.GetInterfaceImplementation(implementation).Interface;
                if (detector.InToken(contract))
                {
                    Report(typeName, $"interface {detector.TokenName(contract)}");
                }
            }

            owners[typeHandle] = (typeName, "type");
            foreach (InterfaceImplementationHandle implementation in type.GetInterfaceImplementations())
            {
                owners[implementation] = (typeName, "interface implementation");
            }

            ReportConstraints(detector, type.GetGenericParameters(), typeName, Report, owners);

            foreach (FieldDefinitionHandle fieldHandle in type.GetFields())
            {
                FieldDefinition field = reader.GetFieldDefinition(fieldHandle);
                string member = $"{typeName}.{reader.GetString(field.Name)}";
                if (field.DecodeSignature(detector, null))
                {
                    Report(member, "field signature");
                }

                owners[fieldHandle] = (member, "field");
            }

            foreach (PropertyDefinitionHandle propertyHandle in type.GetProperties())
            {
                PropertyDefinition property = reader.GetPropertyDefinition(propertyHandle);
                string member = $"{typeName}.{reader.GetString(property.Name)}";
                MethodSignature<bool> signature = property.DecodeSignature(detector, null);
                if (signature.ReturnType || signature.ParameterTypes.Any(parameter => parameter))
                {
                    Report(member, "property signature");
                }

                owners[propertyHandle] = (member, "property");
            }

            foreach (EventDefinitionHandle eventHandle in type.GetEvents())
            {
                EventDefinition definition = reader.GetEventDefinition(eventHandle);
                string member = $"{typeName}.{reader.GetString(definition.Name)}";
                owners[eventHandle] = (member, "event");
                if (detector.InToken(definition.Type))
                {
                    Report(member, $"event type {detector.TokenName(definition.Type)}");
                }
            }

            foreach (MethodDefinitionHandle methodHandle in type.GetMethods())
            {
                MethodDefinition method = reader.GetMethodDefinition(methodHandle);
                string member = $"{typeName}.{reader.GetString(method.Name)}";
                MethodSignature<bool> signature = method.DecodeSignature(detector, null);
                if (signature.ReturnType || signature.ParameterTypes.Any(parameter => parameter))
                {
                    Report(member, "method signature");
                }

                ReportConstraints(detector, method.GetGenericParameters(), member, Report, owners);
                owners[methodHandle] = (member, "method");
                foreach (ParameterHandle parameterHandle in method.GetParameters())
                {
                    Parameter parameter = reader.GetParameter(parameterHandle);
                    owners[parameterHandle] = (member, parameter.SequenceNumber == 0 ? "return value" : $"parameter {reader.GetString(parameter.Name)}");
                }

                if (method.RelativeVirtualAddress != 0)
                {
                    ReportBody(detector, pe.GetMethodBody(method.RelativeVirtualAddress), member, Report);
                }
            }
        }

        // Custom attributes on every target the metadata offers (types, members, parameters, return values, generic
        // parameters and their constraints, interface implementations, the assembly and the module, and the rest): the
        // constructor's signature is checked. Argument values are not decoded (a known limit, see the class summary).
        foreach (CustomAttributeHandle attributeHandle in reader.CustomAttributes)
        {
            CustomAttribute attribute = reader.GetCustomAttribute(attributeHandle);
            bool owned = owners.TryGetValue(attribute.Parent, out (string Member, string Target) owner);
            if ((!owned && includeType is not null) || !detector.InToken(attribute.Constructor))
            {
                continue;
            }

            (string member, string target) = owned ? owner : ($"<{attribute.Parent.Kind}>", attribute.Parent.Kind.ToString());
            uses.Add(new FloatingPointUse(assembly, member, $"custom attribute {detector.TokenName(attribute.Constructor)} on the {target}"));
        }

        return uses;
    }

    private static void ReportConstraints(FloatingPointDetector detector, GenericParameterHandleCollection parameters, string member, Action<string, string> report, Dictionary<EntityHandle, (string Member, string Target)> owners)
    {
        foreach (GenericParameterHandle parameterHandle in parameters)
        {
            GenericParameter generic = detector.Reader.GetGenericParameter(parameterHandle);
            owners[parameterHandle] = (member, $"generic parameter {detector.Reader.GetString(generic.Name)}");
            foreach (GenericParameterConstraintHandle constraintHandle in generic.GetConstraints())
            {
                owners[constraintHandle] = (member, "generic constraint");
                EntityHandle constraint = detector.Reader.GetGenericParameterConstraint(constraintHandle).Type;
                if (detector.InToken(constraint))
                {
                    report(member, $"generic constraint {detector.TokenName(constraint)}");
                }
            }
        }
    }

    private static void ReportBody(FloatingPointDetector detector, MethodBodyBlock body, string member, Action<string, string> report)
    {
        if (!body.LocalSignature.IsNil)
        {
            StandaloneSignature locals = detector.Reader.GetStandaloneSignature(body.LocalSignature);
            if (locals.DecodeLocalSignature(detector, null).Any(local => local))
            {
                report(member, "local variable");
            }
        }

        BlobReader il = body.GetILReader();
        while (il.RemainingBytes > 0)
        {
            int offset = il.Offset;
            ushort value = il.ReadByte();
            if (value == 0xFE)
            {
                value = (ushort)(0xFE00 | il.ReadByte());
            }

            OpCode code = OpCodesByValue[value];
            if (FloatingPointInstructions.TryGetValue(value, out string? instruction))
            {
                report(member, $"IL {instruction} at IL_{offset:x4}");
            }

            switch (code.OperandType)
            {
                case OperandType.InlineField:
                case OperandType.InlineMethod:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.InlineSig:
                    EntityHandle token = MetadataTokens.EntityHandle(il.ReadInt32());
                    if (detector.InToken(token))
                    {
                        report(member, $"{code.Name} {detector.TokenName(token)} at IL_{offset:x4}");
                    }

                    break;
                case OperandType.InlineSwitch:
                    int targets = il.ReadInt32();
                    il.Offset += 4 * targets;
                    break;
                default:
                    il.Offset += OperandSize(code.OperandType);
                    break;
            }
        }
    }

    private static int OperandSize(OperandType operand) => operand switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineBrTarget or OperandType.InlineI or OperandType.InlineString or OperandType.ShortInlineR => 4,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        _ => throw new InvalidOperationException($"Unexpected IL operand type {operand} (R-MON-01 guard)."),
    };

    /// <summary>A signature type provider whose "type" is whether the type holds System.Single, System.Double or System.Half.</summary>
    private sealed class FloatingPointDetector(MetadataReader reader) : ISignatureTypeProvider<bool, object?>
    {
        // The brief's three types, and (planner, after review, 2026-12-19) NFloat and Complex, which compute in binary
        // floating point without naming Single or Double in the caller's code.
        private static readonly HashSet<string> FloatingPointTypes = ["System.Single", "System.Double", "System.Half", "System.Runtime.InteropServices.NFloat", "System.Numerics.Complex"];

        public MetadataReader Reader { get; } = reader;

        public bool GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode is PrimitiveTypeCode.Single or PrimitiveTypeCode.Double;

        public bool GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind) => FloatingPointTypes.Contains(TypeName(handle));

        public bool GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind) => FloatingPointTypes.Contains(TypeName(handle));

        public bool GetTypeFromSpecification(MetadataReader metadata, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            metadata.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public bool GetGenericInstantiation(bool genericType, ImmutableArray<bool> typeArguments) => genericType || typeArguments.Any(argument => argument);

        public bool GetArrayType(bool elementType, ArrayShape shape) => elementType;

        public bool GetSZArrayType(bool elementType) => elementType;

        public bool GetByReferenceType(bool elementType) => elementType;

        public bool GetPointerType(bool elementType) => elementType;

        public bool GetPinnedType(bool elementType) => elementType;

        public bool GetModifiedType(bool modifier, bool unmodifiedType, bool isRequired) => modifier || unmodifiedType;

        public bool GetFunctionPointerType(MethodSignature<bool> signature) => signature.ReturnType || signature.ParameterTypes.Any(parameter => parameter);

        public bool GetGenericMethodParameter(object? genericContext, int index) => false;

        public bool GetGenericTypeParameter(object? genericContext, int index) => false;

        /// <summary>Whether a token in IL or metadata names floating point: the type itself, a generic instantiation, or a member whose signature or declaring type holds it.</summary>
        public bool InToken(EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    return GetTypeFromDefinition(Reader, (TypeDefinitionHandle)handle, 0);
                case HandleKind.TypeReference:
                    return GetTypeFromReference(Reader, (TypeReferenceHandle)handle, 0);
                case HandleKind.TypeSpecification:
                    return GetTypeFromSpecification(Reader, null, (TypeSpecificationHandle)handle, 0);
                case HandleKind.MethodDefinition:
                    MethodSignature<bool> method = Reader.GetMethodDefinition((MethodDefinitionHandle)handle).DecodeSignature(this, null);
                    return method.ReturnType || method.ParameterTypes.Any(parameter => parameter);
                case HandleKind.FieldDefinition:
                    return Reader.GetFieldDefinition((FieldDefinitionHandle)handle).DecodeSignature(this, null);
                case HandleKind.MemberReference:
                    MemberReference reference = Reader.GetMemberReference((MemberReferenceHandle)handle);
                    bool inSignature = reference.GetKind() == MemberReferenceKind.Field
                        ? reference.DecodeFieldSignature(this, null)
                        : InMethodSignature(reference.DecodeMethodSignature(this, null));
                    return inSignature || (reference.Parent.Kind is HandleKind.TypeSpecification && InToken(reference.Parent));
                case HandleKind.MethodSpecification:
                    MethodSpecification specification = Reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                    return specification.DecodeSignature(this, null).Any(argument => argument) || InToken(specification.Method);
                case HandleKind.StandaloneSignature:
                    StandaloneSignature standalone = Reader.GetStandaloneSignature((StandaloneSignatureHandle)handle);
                    return standalone.GetKind() == StandaloneSignatureKind.Method && InMethodSignature(standalone.DecodeMethodSignature(this, null));
                default:
                    return false;
            }
        }

        public string TypeName(TypeDefinitionHandle handle)
        {
            TypeDefinition type = Reader.GetTypeDefinition(handle);
            string name = Reader.GetString(type.Name);
            TypeDefinitionHandle declaring = type.GetDeclaringType();
            return declaring.IsNil ? Qualified(Reader.GetString(type.Namespace), name) : $"{TypeName(declaring)}+{name}";
        }

        public string TypeName(TypeReferenceHandle handle)
        {
            TypeReference type = Reader.GetTypeReference(handle);
            string name = Reader.GetString(type.Name);
            return type.ResolutionScope.Kind == HandleKind.TypeReference
                ? $"{TypeName((TypeReferenceHandle)type.ResolutionScope)}+{name}"
                : Qualified(Reader.GetString(type.Namespace), name);
        }

        /// <summary>A readable name for a token in a failure message: the type, or the member's declaring type and name.</summary>
        public string TokenName(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition => TypeName((TypeDefinitionHandle)handle),
            HandleKind.TypeReference => TypeName((TypeReferenceHandle)handle),
            HandleKind.TypeSpecification => Reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(new SignatureNamer(this), null),
            HandleKind.MethodDefinition => MemberName(Reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType(), Reader.GetMethodDefinition((MethodDefinitionHandle)handle).Name),
            HandleKind.FieldDefinition => MemberName(Reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType(), Reader.GetFieldDefinition((FieldDefinitionHandle)handle).Name),
            HandleKind.MemberReference => $"{ParentName(Reader.GetMemberReference((MemberReferenceHandle)handle).Parent)}::{Reader.GetString(Reader.GetMemberReference((MemberReferenceHandle)handle).Name)}",
            HandleKind.MethodSpecification => MethodSpecificationName(Reader.GetMethodSpecification((MethodSpecificationHandle)handle)),
            HandleKind.StandaloneSignature => "an indirect call signature",
            _ => handle.Kind.ToString(),
        };

        private static bool InMethodSignature(MethodSignature<bool> signature) => signature.ReturnType || signature.ParameterTypes.Any(parameter => parameter);

        private static string Qualified(string ns, string name) => ns.Length == 0 ? name : $"{ns}.{name}";

        private string MemberName(TypeDefinitionHandle declaring, StringHandle name) => $"{TypeName(declaring)}::{Reader.GetString(name)}";

        private string ParentName(EntityHandle parent) => parent.Kind switch
        {
            HandleKind.TypeDefinition => TypeName((TypeDefinitionHandle)parent),
            HandleKind.TypeReference => TypeName((TypeReferenceHandle)parent),
            HandleKind.TypeSpecification => TokenName(parent),
            _ => parent.Kind.ToString(),
        };

        private string MethodSpecificationName(MethodSpecification specification) =>
            $"{TokenName(specification.Method)}<{string.Join(", ", specification.DecodeSignature(new SignatureNamer(this), null))}>";
    }

    /// <summary>Writes a signature type as a readable name for a failure message, such as System.Collections.Generic.List`1&lt;System.Double&gt;.</summary>
    private sealed class SignatureNamer(FloatingPointDetector names) : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => $"System.{typeCode}";

        public string GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind) => names.TypeName(handle);

        public string GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind) => names.TypeName(handle);

        public string GetTypeFromSpecification(MetadataReader metadata, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            metadata.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(", ", typeArguments)}>";

        public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{new string(',', shape.Rank - 1)}]";

        public string GetSZArrayType(string elementType) => $"{elementType}[]";

        public string GetByReferenceType(string elementType) => $"{elementType}&";

        public string GetPointerType(string elementType) => $"{elementType}*";

        public string GetPinnedType(string elementType) => elementType;

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;

        public string GetFunctionPointerType(MethodSignature<string> signature) => $"delegate*<{string.Join(", ", signature.ParameterTypes.Append(signature.ReturnType))}>";

        public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";

        public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
    }
}
