namespace AuxFuelCars
{
    // The master gate. A mod-set change in Manage Mods reloads this mod on the same assembly, and nothing it hooks is ever
    // taken off (an unpatch and re-patch of a detoured game method crashed other mods on 12-04). So the hooks go on once per game
    // process (PatchOnce.cs) and this flag says whether they work: OnModLoad sets it true once the parts are in, OnModUnload sets it
    // false first, and every patch body starts with a test of it, so an unticked mod's hooks hand back the game's own answers until
    // the game restarts. Game-free on purpose: the patch classes read it without loading anything typed by the game.
    internal static class Live
    {
        internal static volatile bool Up;
    }
}
