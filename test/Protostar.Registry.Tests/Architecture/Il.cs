using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace Protostar.Registry.Tests.Architecture;

/// <summary>A small reader of a method's IL, for the architecture tests: which members a type's code refers to, and what an instruction pushed.</summary>
/// <remarks>
/// It decodes instructions from <see cref="MethodBody.GetILAsByteArray"/> and resolves member tokens against the method's
/// module. It follows the compiler: a type's code includes its nested compiler-generated types (lambdas, local functions,
/// async and iterator state machines), and an async method's body is its state machine's <c>MoveNext</c>.
/// </remarks>
internal static class Il
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    /// <summary>One decoded instruction: its offset, opcode and (for a token or string operand) the 4-byte operand.</summary>
    internal readonly record struct Instruction(int Offset, OpCode OpCode, int Operand, int Size)
    {
        public int Next => Offset + Size;
    }

    /// <summary>Every method, constructor and field the IL of <paramref name="type"/> and its compiler-generated nested types refers to.</summary>
    public static IEnumerable<MemberInfo> MembersUsedBy(Type type)
    {
        foreach (var method in MethodsOf(type))
        {
            foreach (var member in MembersUsedBy(method))
                yield return member;
        }
    }

    /// <summary>Every method and constructor of <paramref name="type"/> and its nested types, with a body.</summary>
    public static IEnumerable<MethodBase> MethodsOf(Type type)
    {
        foreach (var nested in new[] { type }.Concat(Nested(type)))
        {
            foreach (var method in nested.GetMethods(All).Cast<MethodBase>().Concat(nested.GetConstructors(All)))
            {
                if (method.GetMethodBody() is not null)
                    yield return method;
            }
        }
    }

    /// <summary>Every method, constructor and field one method's own IL refers to.</summary>
    public static IEnumerable<MemberInfo> MembersUsedBy(MethodBase method)
    {
        foreach (var instruction in Instructions(method))
        {
            if (instruction.OpCode.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok &&
                Resolve(method, instruction.Operand) is { } member)
                yield return member;
        }
    }

    /// <summary>The method whose IL runs the body of <paramref name="method"/>: its state machine's <c>MoveNext</c> when it is async or an iterator, else itself.</summary>
    public static MethodBase Body(MethodBase method)
    {
        var stateMachine = method.GetCustomAttribute<StateMachineAttribute>()?.StateMachineType;
        return stateMachine?.GetMethod("MoveNext", All) ?? method;
    }

    public static IEnumerable<Type> Nested(Type type) =>
        type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(n => new[] { n }.Concat(Nested(n)));

    public static MemberInfo? Resolve(MethodBase method, int token)
    {
        var typeArgs = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        try
        {
            return method.Module.ResolveMember(token, typeArgs, methodArgs) as MemberInfo;
        }
        catch (ArgumentException)
        {
            // A token for a type or a signature rather than a member.
            return null;
        }
    }

    /// <summary>The instructions of one method's own IL, in order.</summary>
    public static List<Instruction> Instructions(MethodBase method)
    {
        var instructions = new List<Instruction>();
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } il)
            return instructions;

        var position = 0;
        while (position < il.Length)
        {
            var start = position;
            OpCode opCode;
            if (il[position] == 0xFE)
            {
                opCode = TwoByte[il[position + 1]];
                position += 2;
            }
            else
            {
                opCode = OneByte[il[position]];
                position += 1;
            }

            var operand = opCode.OperandType switch
            {
                OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok or OperandType.InlineString or OperandType.InlineType
                    or OperandType.InlineSig or OperandType.InlineBrTarget or OperandType.InlineI => BitConverter.ToInt32(il, position),
                OperandType.ShortInlineBrTarget => (sbyte)il[position],
                _ => 0,
            };

            position += opCode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, position)),
                _ => 4,
            };
            instructions.Add(new Instruction(start, opCode, operand, position - start));
        }

        return instructions;
    }

    /// <summary>
    /// The instruction that pushed the argument <paramref name="fromTop"/> places below the top of the stack when the
    /// instruction at <paramref name="call"/> runs (1 is the last argument), found by walking back over stack effects.
    /// </summary>
    /// <returns>The instruction, or <c>null</c> when the walk crosses a branch or a branch target before finding it, so the
    /// producer cannot be read from straight-line code.</returns>
    public static Instruction? Producer(MethodBase method, List<Instruction> instructions, int call, int fromTop)
    {
        var targets = BranchTargets(instructions);
        var wanted = fromTop;
        for (var i = call - 1; i >= 0; i--)
        {
            var instruction = instructions[i];
            if (instruction.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw)
                return null;
            var (pops, pushes) = StackEffect(method, instruction);
            if (wanted <= pushes)
                return pushes == 1 ? instruction : null;
            wanted = wanted - pushes + pops;
            if (targets.Contains(instruction.Offset))
                return null;
        }

        return null;
    }

    /// <summary>The string an <c>ldstr</c> loads.</summary>
    public static string String(MethodBase method, Instruction instruction) => method.Module.ResolveString(instruction.Operand);

    private static HashSet<int> BranchTargets(List<Instruction> instructions)
    {
        var targets = new HashSet<int>();
        foreach (var instruction in instructions)
        {
            if (instruction.OpCode.OperandType is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
                targets.Add(instruction.Next + instruction.Operand);
        }

        return targets;
    }

    private static (int Pops, int Pushes) StackEffect(MethodBase method, Instruction instruction)
    {
        var opCode = instruction.OpCode;
        if (opCode.StackBehaviourPop == StackBehaviour.Varpop || opCode.StackBehaviourPush == StackBehaviour.Varpush)
        {
            if (Resolve(method, instruction.Operand) is not MethodBase callee)
                throw new InvalidOperationException($"Cannot read the stack effect of {opCode.Name} at IL_{instruction.Offset:x4} in {method.DeclaringType?.Name}.{method.Name}.");
            var parameters = callee.GetParameters().Length;
            if (opCode == OpCodes.Newobj)
                return (parameters, 1);
            var pops = parameters + (callee.IsStatic ? 0 : 1);
            var pushes = callee is MethodInfo { ReturnType: var returns } && returns != typeof(void) ? 1 : 0;
            return (pops, pushes);
        }

        return (Pops(opCode.StackBehaviourPop), Pushes(opCode.StackBehaviourPush));
    }

    private static int Pops(StackBehaviour behaviour) => behaviour switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4
            or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4
            or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref or StackBehaviour.Popref_popi_pop1 => 3,
        _ => throw new InvalidOperationException($"Unexpected pop behaviour {behaviour}."),
    };

    private static int Pushes(StackBehaviour behaviour) => behaviour switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1_push1 => 2,
        _ => 1,
    };

    private static readonly OpCode[] OneByte = OpCodeTable(twoByte: false);
    private static readonly OpCode[] TwoByte = OpCodeTable(twoByte: true);

    private static OpCode[] OpCodeTable(bool twoByte)
    {
        var table = new OpCode[256];
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var opCode = (OpCode)field.GetValue(null)!;
            var value = (ushort)opCode.Value;
            if (twoByte ? opCode.Size == 2 : opCode.Size == 1)
                table[value & 0xFF] = opCode;
        }

        return table;
    }
}
