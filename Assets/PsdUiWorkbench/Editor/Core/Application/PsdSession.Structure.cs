using System;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public sealed partial class PsdSession
    {
        public PsdDocumentSnapshot RawDocument { get; private set; }
        public PsdWorkbenchStructureState Structure { get; private set; }
        public string StructureProblem { get; private set; }
        public bool IsWorkbenchGroup(int id) => StructureProblem == null && Structure != null &&
            Structure.Groups.Any(group => group.Id == id);

        private PsdDocumentSnapshot ResolveStructure(PsdDocumentSnapshot raw, PsdWorkbenchStructureState structure)
        {
            RawDocument = raw;
            Structure = raw == null ? null : structure;
            StructureProblem = null;
            if (raw == null || structure == null) return raw;
            try { return PsdWorkbenchStructurePlanner.Project(raw, structure); }
            catch (Exception exception) when (exception is InvalidOperationException || exception is ArgumentException)
            {
                StructureProblem = exception.Message;
                return raw;
            }
        }
    }
}
