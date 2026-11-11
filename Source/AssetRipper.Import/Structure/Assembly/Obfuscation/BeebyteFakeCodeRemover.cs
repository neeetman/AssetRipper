using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AssetRipper.Import.Logging;
using System.Text.RegularExpressions;

namespace AssetRipper.Import.Structure.Assembly.Obfuscation;

/// <summary>
/// Removes the "fake code" that the Beebyte Unity obfuscator injects.
/// </summary>
/// <remarks>
/// Beebyte renames private members to strings of Latin Extended-B letters and adds clones of
/// real methods with shuffled constants that nothing calls. Those clones are harmless at
/// runtime, but they multiply the method count several times and can make the ILSpy
/// decompiler run out of memory. Real code stays reachable from members that kept their
/// names (Unity messages, public API, constructors, accessors), from string-named calls
/// (StartCoroutine/Invoke/SendMessage), and through virtual slots. Everything else whose
/// name is obfuscated is removed. Member names are left unchanged.
/// </remarks>
public static partial class BeebyteFakeCodeRemover
{
	[GeneratedRegex("^[Ȁ-ɏ]+$")]
	private static partial Regex ObfuscatedNameRegex();

	private static void RemoveWhere<T>(IList<T> list, Func<T, bool> predicate)
	{
		for (int i = list.Count - 1; i >= 0; i--)
		{
			if (predicate(list[i]))
			{
				list.RemoveAt(i);
			}
		}
	}

	private static bool IsObfuscated(string? name) => name is not null && ObfuscatedNameRegex().IsMatch(name);

	public static bool IsBeebyteObfuscated(AssemblyDefinition assembly)
	{
		return assembly.Modules.SelectMany(m => m.GetAllTypes()).Any(t =>
			(t.Name?.Value ?? "").StartsWith("__BB_OBFUSCATOR_VERSION_", StringComparison.Ordinal));
	}

	/// <returns>The number of methods removed.</returns>
	public static int Process(AssemblyDefinition assembly)
	{
		int removed = 0;
		foreach (ModuleDefinition module in assembly.Modules)
		{
			removed += Process(module);
		}
		return removed;
	}

	private static int Process(ModuleDefinition module)
	{
		List<TypeDefinition> allTypes = module.GetAllTypes().ToList();
		HashSet<TypeDefinition> liveTypes = [];
		HashSet<MethodDefinition> liveMethods = [];
		HashSet<string> strings = [];
		Queue<MethodDefinition> work = new();

		bool IsRoot(MethodDefinition method) => !IsObfuscated(method.Name) || strings.Contains(method.Name!);

		void AddMethod(MethodDefinition? method)
		{
			if (method is not null && method.DeclaringType?.DeclaringModule == module && liveMethods.Add(method))
			{
				work.Enqueue(method);
				AddType(method.DeclaringType);
			}
		}

		void AddType(TypeDefinition? type)
		{
			if (type is null || type.DeclaringModule != module || !liveTypes.Add(type))
			{
				return;
			}
			AddType(type.DeclaringType);
			AddTypeRef(type.BaseType);
			foreach (MethodDefinition method in type.Methods)
			{
				if (IsRoot(method))
				{
					AddMethod(method);
				}
			}
			foreach (FieldDefinition field in type.Fields)
			{
				AddTypeSig(field.Signature?.FieldType);
			}
		}

		void AddTypeRef(ITypeDefOrRef? type)
		{
			switch (type)
			{
				case TypeDefinition definition:
					AddType(definition);
					break;
				case TypeSpecification specification:
					AddTypeSig(specification.Signature);
					break;
			}
		}

		void AddTypeSig(TypeSignature? signature)
		{
			switch (signature)
			{
				case null:
					return;
				case GenericInstanceTypeSignature generic:
					AddTypeRef(generic.GenericType);
					foreach (TypeSignature argument in generic.TypeArguments)
					{
						AddTypeSig(argument);
					}
					return;
				case TypeSpecificationSignature specification:
					AddTypeSig(specification.BaseType);
					return;
				case TypeDefOrRefSignature typeDefOrRef:
					AddTypeRef(typeDefOrRef.Type);
					return;
			}
		}

		TypeDefinition? LocalType(ITypeDefOrRef? type) => type switch
		{
			TypeDefinition definition => definition,
			TypeSpecification { Signature: GenericInstanceTypeSignature generic } => LocalType(generic.GenericType),
			_ => null,
		};

		MethodDefinition? LocalMethod(IMethodDescriptor descriptor)
		{
			switch (descriptor)
			{
				case MethodDefinition definition:
					return definition;
				case MethodSpecification specification:
					return specification.Method is { } inner ? LocalMethod(inner) : null;
				case MemberReference reference when LocalType(reference.DeclaringType as ITypeDefOrRef) is { } owner:
					int count = (reference.Signature as MethodSignature)?.ParameterTypes.Count ?? -1;
					return owner.Methods.FirstOrDefault(m => m.Name == reference.Name && m.Signature?.ParameterTypes.Count == count);
				default:
					return null;
			}
		}

		bool OverridesLiveSlot(MethodDefinition method)
		{
			if (!method.IsVirtual || method.DeclaringType is null)
			{
				return false;
			}
			int count = method.Signature?.ParameterTypes.Count ?? 0;
			bool Same(MethodDefinition other) => other.Name == method.Name && other.Signature?.ParameterTypes.Count == count && liveMethods.Contains(other);
			for (TypeDefinition? type = method.DeclaringType; type is not null; type = LocalType(type.BaseType))
			{
				if (type != method.DeclaringType && type.Methods.Any(Same))
				{
					return true;
				}
				foreach (InterfaceImplementation implementation in type.Interfaces)
				{
					if (LocalType(implementation.Interface) is { } face && face.Methods.Any(Same))
					{
						return true;
					}
				}
			}
			foreach (MethodImplementation implementation in method.DeclaringType.MethodImplementations)
			{
				if (implementation.Body == method && implementation.Declaration is { } declaration && LocalMethod(declaration) is { } target && liveMethods.Contains(target))
				{
					return true;
				}
			}
			return false;
		}

		foreach (TypeDefinition type in allTypes)
		{
			if (type.DeclaringType is null && !IsObfuscated(type.Name))
			{
				AddType(type);
			}
		}

		bool changed = true;
		while (changed)
		{
			changed = false;
			while (work.Count > 0)
			{
				MethodDefinition method = work.Dequeue();
				if (method.Signature is { } signature)
				{
					AddTypeSig(signature.ReturnType);
					foreach (TypeSignature parameter in signature.ParameterTypes)
					{
						AddTypeSig(parameter);
					}
				}
				if (method.CilMethodBody is not { } body)
				{
					continue;
				}
				foreach (CilLocalVariable local in body.LocalVariables)
				{
					AddTypeSig(local.VariableType);
				}
				foreach (CilInstruction instruction in body.Instructions)
				{
					switch (instruction.Operand)
					{
						case IMethodDescriptor callee:
							AddTypeRef(callee.DeclaringType as ITypeDefOrRef);
							if (callee is MethodSpecification { Signature: { } genericArguments })
							{
								foreach (TypeSignature argument in genericArguments.TypeArguments)
								{
									AddTypeSig(argument);
								}
							}
							AddMethod(LocalMethod(callee));
							break;
						case IFieldDescriptor field:
							AddTypeRef(field.DeclaringType as ITypeDefOrRef);
							AddTypeSig(field.Signature?.FieldType);
							break;
						case ITypeDefOrRef type:
							AddTypeRef(type);
							break;
						case string text:
							if (strings.Add(text))
							{
								changed = true;
							}
							break;
					}
				}
			}
			foreach (TypeDefinition type in liveTypes.ToList())
			{
				foreach (MethodDefinition method in type.Methods)
				{
					if (!liveMethods.Contains(method) && (IsRoot(method) || OverridesLiveSlot(method)))
					{
						AddMethod(method);
						changed = true;
					}
				}
			}
		}

		int removed = 0;
		foreach (TypeDefinition type in allTypes)
		{
			if (!liveTypes.Contains(type))
			{
				continue;
			}
			foreach (MethodDefinition method in type.Methods.Where(m => !liveMethods.Contains(m)).ToList())
			{
				foreach (PropertyDefinition property in type.Properties)
				{
					RemoveWhere(property.Semantics, s => s.Method == method);
				}
				foreach (EventDefinition @event in type.Events)
				{
					RemoveWhere(@event.Semantics, s => s.Method == method);
				}
				RemoveWhere(type.MethodImplementations, i => i.Body == method);
				type.Methods.Remove(method);
				removed++;
			}
			RemoveWhere(type.Properties, p => p.Semantics.Count == 0);
			RemoveWhere(type.Events, e => e.Semantics.Count == 0);
		}
		foreach (TypeDefinition type in allTypes)
		{
			if (liveTypes.Contains(type) || type.Name == "<Module>")
			{
				continue;
			}
			removed += type.Methods.Count;
			if (type.DeclaringType is { } parent)
			{
				parent.NestedTypes.Remove(type);
			}
			else
			{
				module.TopLevelTypes.Remove(type);
			}
		}

		Logger.Info(LogCategory.Import, $"Beebyte fake code removed from {module.Name}: {removed} methods; {liveMethods.Count} kept");
		return removed;
	}
}
