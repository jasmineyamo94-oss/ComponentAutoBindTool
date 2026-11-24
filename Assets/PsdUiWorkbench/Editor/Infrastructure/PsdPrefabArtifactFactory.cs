using System;
using System.IO;
using System.Security.Cryptography;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Infrastructure
{
    internal static class PsdPrefabArtifactFactory
    {
        internal static PsdPrefabArtifact Create(string path)
        {
            using (var sha = SHA256.Create())
                return new PsdPrefabArtifact(path, null, BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", ""));
        }
    }
}
