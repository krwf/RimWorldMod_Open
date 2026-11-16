using Verse;

namespace KRWF.RimKata
{
    // Personal settings retain legacy profiles. Session transport uses detached
    // copies of this same shape for the complete catalog, including XML profiles.
    public sealed class RimKataProfileRecord : IExposable
    {
        public string id;
        public string name;
        public int version;
        public RimKataSettingsProfile values;

        public void ExposeData()
        {
            Scribe_Values.Look(ref id, "id");
            Scribe_Values.Look(ref name, "name");
            Scribe_Values.Look(ref version, "version", 0);
            Scribe_Deep.Look(ref values, "values");
        }
    }
}
