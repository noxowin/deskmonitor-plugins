namespace LocalSendPlugin
{
    internal static class DeviceSymbols
    {
        // DeskMonitor adds the nonzero fill rule. Wind each screen in reverse to cut it out.
        public const string Phone =
            "M16 2 L32 2 Q37 2 37 7 L37 41 Q37 46 32 46 L16 46 Q11 46 11 41 L11 7 Q11 2 16 2 Z "
            + "M16 6 Q15 6 15 7 L15 37 L33 37 L33 7 Q33 6 32 6 Z M20 40 L20 42 L28 42 L28 40 Z";
        public const string Tablet =
            "M7 7 L41 7 Q46 7 46 12 L46 36 Q46 41 41 41 L7 41 Q2 41 2 36 L2 12 Q2 7 7 7 Z "
            + "M7 11 Q6 11 6 12 L6 36 Q6 37 7 37 L38 37 L38 11 Z M41 21 L41 27 L43 27 L43 21 Z";
        public const string Computer =
            "M6 5 L42 5 Q46 5 46 9 L46 31 Q46 35 42 35 L27 35 L27 39 L36 39 L36 43 "
            + "L12 43 L12 39 L21 39 L21 35 L6 35 Q2 35 2 31 L2 9 Q2 5 6 5 Z "
            + "M6 9 L6 30 L42 30 L42 9 Z";

        public static readonly MonitorPlugin.DevicePanelSymbols Panel = new MonitorPlugin.DevicePanelSymbols
        {
            Phone = Phone,
            Tablet = Tablet,
            Computer = Computer,
        };
    }
}