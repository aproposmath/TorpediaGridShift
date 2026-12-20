#:package Mono.Cecil@0.11.6
// Writes compile-only stand-ins for the game assemblies a mod uses, so the mod builds without the game, as on
// GitHub Actions. Each stand-in keeps the types and members the mod uses, with what their signatures need, and no
// code. Their version is 0.0.0.0, so the mod loads with any game version.
// Usage: dotnet run --file tools/StubGen.cs -- <folder with the game's DLLs> <mod DLL built against them> <mod source folder>
//     <output folder> [<folders with the mod's other references, such as TorpediaML>...]
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

string refs = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[3]);
DefaultAssemblyResolver resolver = new();
resolver.AddSearchDirectory(refs);
args[4..].ToList().ForEach(resolver.AddSearchDirectory);
ModuleDefinition mod = ModuleDefinition.ReadModule(args[1], new ReaderParameters { AssemblyResolver = resolver });

// Members named in the source, for nameof and the names Harmony patches by string
HashSet<string> names = [.. Directory.EnumerateFiles(args[2], "*.cs", SearchOption.AllDirectories)
    .Where(file => !Path.GetRelativePath(args[2], file).Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin" or "tools"))
    .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"[A-Za-z_]\w*").Select(match => match.Value))];

string runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
HashSet<TypeDefinition> types = [];
HashSet<IMemberDefinition> members = [];
Queue<IMemberDefinition> queue = new();

foreach (TypeReference type in mod.GetTypeReferences())
{
    KeepType(type);
}
foreach (MemberReference member in mod.GetMemberReferences())
{
    KeepType(member.DeclaringType);
    if (IsGame(member.DeclaringType))
    {
        Keep(member switch
        {
            MethodReference method => method.Resolve(),
            FieldReference field => field.Resolve(),
            _ => null,
        });
    }
}
foreach (ICustomAttributeProvider provider in Providers(mod))
{
    foreach (CustomAttribute attribute in provider.CustomAttributes)
    {
        foreach (CustomAttributeArgument argument in attribute.ConstructorArguments.Concat(attribute.Properties.Select(p => p.Argument)).Concat(attribute.Fields.Select(f => f.Argument)))
        {
            KeepArgument(argument);
        }
    }
}
while (queue.TryDequeue(out IMemberDefinition? next))
{
    Close(next);
}

Directory.CreateDirectory(output);
foreach (AssemblyDefinition assembly in types.Select(type => type.Module.Assembly).Distinct())
{
    Strip(assembly);
    string file = Path.Combine(output, assembly.Name.Name + ".dll");
    assembly.Write(file);
    Console.WriteLine($"{file}: {types.Count(type => type.Module.Assembly == assembly)} type(s)");
}

bool IsGame(TypeReference? type)
{
    string? name = type?.Scope switch
    {
        AssemblyNameReference reference => reference.Name,
        ModuleDefinition module => module.Assembly.Name.Name,
        _ => null,
    };
    return name is not null && File.Exists(Path.Combine(refs, name + ".dll")) && !File.Exists(Path.Combine(runtime, name + ".dll"));
}

void Keep(IMemberDefinition? member)
{
    if (member is TypeDefinition type ? types.Add(type) : member is not null && members.Add(member))
    {
        queue.Enqueue(member);
    }
}

void KeepType(TypeReference? type)
{
    switch (type)
    {
        case null or GenericParameter:
            return;
        case GenericInstanceType generic:
            KeepType(generic.ElementType);
            generic.GenericArguments.ToList().ForEach(KeepType);
            return;
        case RequiredModifierType required:
            KeepType(required.ModifierType);
            KeepType(required.ElementType);
            return;
        case OptionalModifierType optional:
            KeepType(optional.ModifierType);
            KeepType(optional.ElementType);
            return;
        case FunctionPointerType pointer:
            KeepType(pointer.ReturnType);
            pointer.Parameters.ToList().ForEach(parameter => KeepType(parameter.ParameterType));
            return;
        case TypeSpecification specification:
            KeepType(specification.ElementType);
            return;
    }
    if (IsGame(type))
    {
        Keep(type.Resolve());
    }
}

void KeepArgument(CustomAttributeArgument argument)
{
    if (argument.Value is TypeReference type)
    {
        KeepType(type);
    }
    else if (argument.Value is CustomAttributeArgument inner)
    {
        KeepArgument(inner);
    }
    else if (argument.Value is CustomAttributeArgument[] array)
    {
        array.ToList().ForEach(KeepArgument);
    }
}

void KeepGenericParameters(IGenericParameterProvider provider)
{
    foreach (GenericParameter parameter in provider.GenericParameters)
    {
        parameter.Constraints.ToList().ForEach(constraint => KeepType(constraint.ConstraintType));
        KeepAttributes(parameter);
    }
}

void KeepAttributes(ICustomAttributeProvider provider)
{
    foreach (CustomAttribute attribute in provider.CustomAttributes.Where(Allowed))
    {
        KeepType(attribute.AttributeType);
    }
}

void Close(IMemberDefinition member)
{
    KeepType(member.DeclaringType);
    KeepAttributes(member);
    switch (member)
    {
        case TypeDefinition type:
            KeepType(type.BaseType);
            type.Interfaces.ToList().ForEach(i => KeepType(i.InterfaceType));
            KeepGenericParameters(type);
            bool isDelegate = type.BaseType?.FullName == "System.MulticastDelegate";
            foreach (FieldDefinition field in type.Fields.Where(field => type.IsEnum || (type.IsValueType && !field.IsStatic) || names.Contains(field.Name)))
            {
                Keep(field);
            }
            foreach (MethodDefinition method in type.Methods.Where(method => isDelegate || names.Contains(method.Name)))
            {
                Keep(method);
            }
            foreach (PropertyDefinition property in type.Properties.Where(property => names.Contains(property.Name)))
            {
                Keep(property);
            }
            foreach (EventDefinition @event in type.Events.Where(@event => names.Contains(@event.Name)))
            {
                Keep(@event);
            }
            break;
        case MethodDefinition method:
            KeepType(method.ReturnType);
            KeepAttributes(method.MethodReturnType);
            KeepGenericParameters(method);
            foreach (ParameterDefinition parameter in method.Parameters)
            {
                KeepType(parameter.ParameterType);
                KeepAttributes(parameter);
            }
            if (method.IsGetter || method.IsSetter)
            {
                Keep(method.DeclaringType.Properties.FirstOrDefault(p => p.GetMethod == method || p.SetMethod == method));
            }
            if (method.IsAddOn || method.IsRemoveOn)
            {
                Keep(method.DeclaringType.Events.FirstOrDefault(e => e.AddMethod == method || e.RemoveMethod == method));
            }
            break;
        case FieldDefinition field:
            KeepType(field.FieldType);
            break;
        case PropertyDefinition property:
            KeepType(property.PropertyType);
            property.Parameters.ToList().ForEach(parameter => KeepType(parameter.ParameterType));
            Keep(property.GetMethod);
            Keep(property.SetMethod);
            break;
        case EventDefinition @event:
            KeepType(@event.EventType);
            Keep(@event.AddMethod);
            Keep(@event.RemoveMethod);
            break;
    }
}

// Attributes the compiler reads: ref safety, readonly and ref structs, extension methods, params, indexers, flags,
// obsolete, nullability. Others would pull in their own types.
static bool Allowed(CustomAttribute attribute) =>
    attribute.AttributeType.Namespace is "System" or "System.Runtime.CompilerServices" or "System.Reflection"
        or "System.Diagnostics.CodeAnalysis" or "Microsoft.CodeAnalysis";

static IEnumerable<ICustomAttributeProvider> Providers(ModuleDefinition module)
{
    yield return module.Assembly;
    yield return module;
    foreach (TypeDefinition type in module.GetTypes())
    {
        yield return type;
        foreach (MethodDefinition method in type.Methods)
        {
            yield return method;
            foreach (ParameterDefinition parameter in method.Parameters)
            {
                yield return parameter;
            }
        }
        foreach (FieldDefinition field in type.Fields)
        {
            yield return field;
        }
        foreach (PropertyDefinition property in type.Properties)
        {
            yield return property;
        }
    }
}

void Strip(AssemblyDefinition assembly)
{
    ModuleDefinition module = assembly.MainModule;
    StripAttributes(assembly);
    StripAttributes(module);
    module.Resources.Clear();
    // An IL-only image for any CPU, without the precompiled code and the strong name signature
    module.Attributes = ModuleAttributes.ILOnly;
    module.Architecture = TargetArchitecture.I386;
    assembly.Name.Version = new Version(0, 0, 0, 0);
    foreach (AssemblyNameReference reference in module.AssemblyReferences.Where(r => File.Exists(Path.Combine(refs, r.Name + ".dll")) && !File.Exists(Path.Combine(runtime, r.Name + ".dll"))))
    {
        reference.Version = new Version(0, 0, 0, 0);
    }
    StripTypes(module.Types);
}

void StripTypes(IList<TypeDefinition> list)
{
    foreach (TypeDefinition type in list.ToList())
    {
        if (type.Name == "<Module>")
        {
            type.Methods.Clear();
            type.Fields.Clear();
            continue;
        }
        if (!types.Contains(type))
        {
            list.Remove(type);
            continue;
        }
        StripAttributes(type);
        type.SecurityDeclarations.Clear();
        type.GenericParameters.ToList().ForEach(StripAttributes);
        type.Interfaces.ToList().ForEach(StripAttributes);
        RemoveUnkept(type.Fields);
        RemoveUnkept(type.Properties);
        RemoveUnkept(type.Events);
        RemoveUnkept(type.Methods);
        type.Fields.ToList().ForEach(StripAttributes);
        type.Properties.ToList().ForEach(StripAttributes);
        type.Events.ToList().ForEach(StripAttributes);
        foreach (MethodDefinition method in type.Methods)
        {
            StripAttributes(method);
            StripAttributes(method.MethodReturnType);
            method.Parameters.ToList().ForEach(StripAttributes);
            method.GenericParameters.ToList().ForEach(StripAttributes);
            method.SecurityDeclarations.Clear();
            method.Overrides.Clear();
            if (method.IsPInvokeImpl)
            {
                method.IsPInvokeImpl = false;
                method.PInvokeInfo = null;
                method.IsPreserveSig = false;
            }
            if (method.HasBody || (!method.IsAbstract && !method.IsRuntime && !method.IsInternalCall))
            {
                method.Body = new MethodBody(method);
                ILProcessor il = method.Body.GetILProcessor();
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Throw);
            }
        }
        StripTypes(type.NestedTypes);
    }
}

void RemoveUnkept<T>(IList<T> list) where T : IMemberDefinition
{
    foreach (T member in list.Where(member => !members.Contains(member)).ToList())
    {
        list.Remove(member);
    }
}

static void StripAttributes(ICustomAttributeProvider provider)
{
    foreach (CustomAttribute attribute in provider.CustomAttributes.Where(attribute => !Allowed(attribute)).ToList())
    {
        provider.CustomAttributes.Remove(attribute);
    }
}
