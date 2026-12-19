// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
// Dumps (and optionally NOPs a range of) the IL of one method in a .NET assembly.
// usage: ilpatch <dll> <Type> <Method> [nopFrom nopTo outDll]
using System; using System.IO; using System.Linq; using System.Reflection.Metadata; using System.Reflection.Metadata.Ecma335; using System.Reflection.PortableExecutable;
var bytes = File.ReadAllBytes(args[0]);
using var pe = new PEReader(new MemoryStream(bytes));
var md = pe.GetMetadataReader();
foreach (var th in md.TypeDefinitions)
{
    var t = md.GetTypeDefinition(th);
    if (md.GetString(t.Name) != args[1]) continue;
    foreach (var mh in t.GetMethods())
    {
        var m = md.GetMethodDefinition(mh);
        if (md.GetString(m.Name) != args[2]) continue;
        var body = pe.GetMethodBody(m.RelativeVirtualAddress);
        var il = body.GetILBytes();
        var sec = pe.PEHeaders.SectionHeaders.First(s => m.RelativeVirtualAddress >= s.VirtualAddress && m.RelativeVirtualAddress < s.VirtualAddress + s.VirtualSize);
        int fileOff = m.RelativeVirtualAddress - sec.VirtualAddress + sec.PointerToRawData;
        int hdr = (bytes[fileOff] & 3) == 2 ? 1 : 12;   // tiny or fat header
        int ilStart = fileOff + hdr;
        Console.WriteLine($"{args[1]}.{args[2]}: IL {il.Length} bytes at file offset 0x{ilStart:x}");
        string Tok(int tok)
        {
            if ((tok >> 24) == 0x70) return "\"" + md.GetUserString(MetadataTokens.UserStringHandle(tok & 0xffffff)) + "\"";
            try {
                var h = MetadataTokens.EntityHandle(tok);
                if (h.Kind == HandleKind.MemberReference) { var r = md.GetMemberReference((MemberReferenceHandle)h); string parent = r.Parent.Kind == HandleKind.TypeReference ? md.GetString(md.GetTypeReference((TypeReferenceHandle)r.Parent).Name) : r.Parent.Kind == HandleKind.TypeDefinition ? md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)r.Parent).Name) : "?"; return parent + "::" + md.GetString(r.Name); }
                if (h.Kind == HandleKind.MethodDefinition) { var d = md.GetMethodDefinition((MethodDefinitionHandle)h); return md.GetString(md.GetTypeDefinition(d.GetDeclaringType()).Name) + "::" + md.GetString(d.Name); }
                if (h.Kind == HandleKind.FieldDefinition) { var f = md.GetFieldDefinition((FieldDefinitionHandle)h); return md.GetString(md.GetTypeDefinition(f.GetDeclaringType()).Name) + "::" + md.GetString(f.Name); }
            } catch { }
            if ((tok >> 24) == 0x70) return "\"" + md.GetUserString(MetadataTokens.UserStringHandle(tok & 0xffffff)) + "\"";
            return $"tok {tok:x8}";
        }
        // minimal decoder for the opcodes this kind of method uses
        int i = 0;
        while (i < il.Length)
        {
            byte op = il[i]; string text; int len;
            switch (op)
            {
                case 0x28: case 0x6F: case 0x7B: case 0x7E: case 0x80: case 0x7D: case 0x73: case 0x8C: case 0x74: case 0x75: case 0x72:
                    int tok = BitConverter.ToInt32(il, i + 1);
                    string name = op switch { 0x28 => "call", 0x6F => "callvirt", 0x7B => "ldfld", 0x7E => "ldsfld", 0x80 => "stsfld", 0x7D => "stfld", 0x73 => "newobj", 0x8C => "box", 0x74 => "castclass", 0x75 => "isinst", _ => "ldstr" };
                    text = $"{name} {Tok(tok)}"; len = 5; break;
                case 0x02: text = "ldarg.0"; len = 1; break;
                case 0x03: text = "ldarg.1"; len = 1; break;
                case 0x17: text = "ldc.i4.1"; len = 1; break;
                case 0x16: text = "ldc.i4.0"; len = 1; break;
                case 0x26: text = "pop"; len = 1; break;
                case 0x2A: text = "ret"; len = 1; break;
                case 0x00: text = "nop"; len = 1; break;
                case 0x14: text = "ldnull"; len = 1; break;
                default: text = $"op {op:x2} (stop decoding)"; len = il.Length - i; break;
            }
            Console.WriteLine($"  IL_{i:x4}: {text}");
            i += len;
        }
        if (args.Length >= 6)
        {
            int from = Convert.ToInt32(args[3], 16), to = Convert.ToInt32(args[4], 16);
            for (int k = from; k < to; k++) bytes[ilStart + k] = 0x00;
            File.WriteAllBytes(args[5], bytes);
            Console.WriteLine($"NOPed IL_{from:x4}..IL_{to:x4} -> {args[5]}");
        }
    }
}
