using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

namespace GuixuBench;

// The loader only proves that hooks bind. A game member missing from another build throws later, when the method that
// uses it first runs, so this resolves every member the shipped DLLs refer to against the given game build.
internal static class ReferenceCheck
{
    public static bool Run(string gameBin, IReadOnlyList<string> modDlls)
    {
        bool ok = modDlls.Count > 0;
        foreach (string modDll in modDlls)
        {
            using var resolver = new DefaultAssemblyResolver();
            // A copied game folder can hold dead links to the .NET files, so those come from the running .NET first.
            resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
            resolver.AddSearchDirectory(gameBin);
            using var module = ModuleDefinition.ReadModule(modDll, new ReaderParameters { AssemblyResolver = resolver });
            var missing = module.GetMemberReferences().Where(m => !m.DeclaringType.IsArray && !Resolves(m)).Select(m => m.FullName)
                .Concat(module.GetTypeReferences().Where(t => !Resolves(t)).Select(t => t.FullName))
                .Distinct().ToList();
            foreach (string name in missing)
            {
                Console.Error.WriteLine("FAIL: missing " + name);
            }
            Console.WriteLine($"{(missing.Count == 0 ? "PASS" : "FAILED")}: {Path.GetFileName(modDll)} against {Path.GetFileName(gameBin.TrimEnd('/'))}, missing={missing.Count}");
            ok &= missing.Count == 0;
        }
        return ok;
    }

    private static bool Resolves(MemberReference member)
    {
        try
        {
            return member.Resolve() != null;
        }
        catch (AssemblyResolutionException)
        {
            return false;
        }
    }
}
