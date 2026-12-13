using System;
using System.Runtime.InteropServices;

namespace HuaweiSharePlugin
{
    internal static class PhysicalNetwork
    {
        private const byte HardwareInterface = 0x01;
        private const byte FilterInterface = 0x02;
        private const byte NotMediaConnected = 0x10;
        private const byte EndPointInterface = 0x80;
        private const int NormalWithoutStatistics = 2;

        internal static bool IsConnectedHardware(int index)
        {
            var row = new InterfaceRow { Index = (uint)index };
            uint result;
            try { result = GetIfEntry2Ex(NormalWithoutStatistics, ref row); }
            catch (EntryPointNotFoundException) { result = GetIfEntry2(ref row); }

            return result == 0 &&
                (row.Flags & (HardwareInterface | FilterInterface | NotMediaConnected | EndPointInterface)) == HardwareInterface;
        }

        // MIB_IF_ROW2 includes the fixed UTF-16 alias/description buffers and trailing
        // uint64 counters. Only InterfaceIndex and InterfaceAndOperStatusFlags are used.
        // https://learn.microsoft.com/windows/win32/api/netioapi/ns-netioapi-mib_if_row2
        [StructLayout(LayoutKind.Explicit, Size = 1352)]
        private struct InterfaceRow
        {
            [FieldOffset(8)] public uint Index;
            [FieldOffset(1152)] public byte Flags;
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetIfEntry2Ex(int level, ref InterfaceRow row);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetIfEntry2(ref InterfaceRow row);
    }
}
