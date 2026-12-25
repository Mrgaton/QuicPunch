// Desvía una función nativa del propio proceso (x64): salta a la nuestra y deja un trampolín para llamar a la original.
using System.Runtime.InteropServices;

namespace QuicNet.Warp.AddOn;

internal static unsafe class Detour
{
    private const int Patch = 5, JumpSize = 14;

    [DllImport("kernel32")] private static extern int VirtualProtect(void* address, nuint size, uint protect, uint* old);
    [DllImport("kernel32")] private static extern void* VirtualAlloc(void* address, nuint size, uint type, uint protect);
    [DllImport("kernel32")] private static extern int FlushInstructionCache(nint process, void* address, nuint size);

    /// <summary>Redirects <paramref name="function"/> to <paramref name="replacement"/> and returns the original to call.</summary>
    internal static nint Install(nint function, nint replacement)
    {
        byte* target = Follow((byte*)function);
        int length = 0;
        while (length < Patch) length += Length(target + length, out _);

        // El bloque tiene que estar a menos de 2 GB para llegar con un salto de cinco bytes.
        byte* block = AllocateNear(target);
        Jump(block, replacement);
        byte* trampoline = block + 16;
        for (int done = 0; done < length;)
        {
            int size = Length(target + done, out int relative);
            Buffer.MemoryCopy(target + done, trampoline + done, size, size);
            // Una dirección relativa a la instrucción hay que rehacerla desde su sitio nuevo.
            if (relative >= 0) *(int*)(trampoline + done + relative) = checked((int)(*(int*)(target + done + relative) + (target - trampoline)));
            done += size;
        }
        Jump(trampoline + length, (nint)(target + length));

        uint old;
        if (VirtualProtect(target, 8, 0x40, &old) == 0) throw new InvalidOperationException("The function cannot be modified.");
        long word = *(long*)target;
        byte* bytes = (byte*)&word;
        bytes[0] = 0xE9;
        *(int*)(bytes + 1) = checked((int)(block - (target + Patch)));
        // Las funciones del sistema están alineadas: los ocho bytes cambian de una vez.
        Interlocked.Exchange(ref *(long*)target, word);
        VirtualProtect(target, 8, old, &old);
        FlushInstructionCache(-1, target, 8);
        return (nint)trampoline;
    }

    private static void Jump(byte* at, nint to)
    {
        at[0] = 0xFF;
        at[1] = 0x25;
        *(int*)(at + 2) = 0;
        *(nint*)(at + 6) = to;
    }

    // Muchas exportaciones son solo un salto a la función de verdad.
    private static byte* Follow(byte* code)
    {
        for (int hop = 0; hop < 4; hop++)
        {
            if (code[0] == 0xE9) code += 5 + *(int*)(code + 1);
            else if (code[0] == 0xFF && code[1] == 0x25) code = *(byte**)(code + 6 + *(int*)(code + 2));
            else if (code[0] == 0x48 && code[1] == 0xFF && code[2] == 0x25) code = *(byte**)(code + 7 + *(int*)(code + 3));
            else break;
        }
        return code;
    }

    private static byte* AllocateNear(byte* target)
    {
        const long Step = 0x10000, Reach = 0x7ff00000;
        long origin = (long)target & ~(Step - 1);
        for (long distance = Step; distance < Reach; distance += Step)
        {
            foreach (long address in (ReadOnlySpan<long>)[origin - distance, origin + distance])
            {
                if (address <= 0) continue;
                void* block = VirtualAlloc((void*)address, 4096, 0x3000, 0x40);
                if (block != null) return (byte*)block;
            }
        }
        throw new InvalidOperationException("No memory near the function.");
    }

    // Longitud de las instrucciones que abren una función. Ante una que no conoce, no se toca la función.
    internal static int Length(byte* code, out int relative)
    {
        relative = -1;
        int at = 0, immediate = 0;
        bool wide = false, small = false, modRm = true;
        while (code[at] is 0x66 or 0xF2 or 0xF3) small |= code[at++] == 0x66;
        if ((code[at] & 0xF0) == 0x40) wide = (code[at++] & 8) != 0;
        byte opcode = code[at++];
        if (opcode == 0x0F)
        {
            byte second = code[at++];
            if (second is not (0x10 or 0x11 or 0x1F or 0x28 or 0x29 or 0x57 or 0x6F or 0x7F or 0xAF or 0xB6 or 0xB7 or 0xBE or 0xBF or (>= 0x40 and <= 0x4F)))
                throw new NotSupportedException($"Unknown instruction 0F {second:X2}.");
        }
        else switch (opcode)
        {
            case (>= 0x50 and <= 0x5F) or 0x90: modRm = false; break;
            case 0x68: modRm = false; immediate = 4; break;
            case 0x6A: modRm = false; immediate = 1; break;
            case >= 0xB8 and <= 0xBF: modRm = false; immediate = wide ? 8 : small ? 2 : 4; break;
            case 0x01 or 0x03 or 0x09 or 0x0B or 0x21 or 0x23 or 0x29 or 0x2B or 0x31 or 0x33 or 0x39 or 0x3B or 0x63 or
                 0x84 or 0x85 or 0x88 or 0x89 or 0x8A or 0x8B or 0x8D: break;
            case 0x80 or 0x83 or 0xC6: immediate = 1; break;
            case 0x81 or 0xC7: immediate = small ? 2 : 4; break;
            default: throw new NotSupportedException($"Unknown instruction {opcode:X2}.");
        }
        if (modRm)
        {
            byte value = code[at++];
            int mod = value >> 6, register = value & 7;
            if (mod != 3)
            {
                if (register == 4)
                {
                    byte sib = code[at++];
                    if (mod == 0 && (sib & 7) == 5) at += 4;
                }
                else if (mod == 0 && register == 5)
                {
                    relative = at;
                    at += 4;
                }
                if (mod == 1) at++;
                else if (mod == 2) at += 4;
            }
        }
        return at + immediate;
    }
}
