using System;
using System.Runtime.InteropServices;

namespace Service
{
    // Native memory a capture library writes into, with a guard band before and after it: a write
    // into a band means the library's idea of the structure differs from ours on this TV
    // (SecVideoPlane, SecScreenCapture stop calling it then). Never freed: the library may keep the
    // pointers.
    sealed unsafe class GuardedBuffer
    {
        public const int GuardBytes = 128;
        private const byte Guard = 0xA5;

        private readonly IntPtr _allocation;
        private readonly int _size;

        public GuardedBuffer(int size)
        {
            _size = size;
            _allocation = Marshal.AllocHGlobal(size + 2 * GuardBytes);
            Pointer = IntPtr.Add(_allocation, GuardBytes);
            new Span<byte>((void*)_allocation, GuardBytes).Fill(Guard);
            Span.Clear();
            new Span<byte>((void*)IntPtr.Add(Pointer, size), GuardBytes).Fill(Guard);
        }

        public IntPtr Pointer { get; }
        public int Size => _size;
        public Span<byte> Span => new Span<byte>((void*)Pointer, _size);

        public bool GuardsIntact => Intact((byte*)_allocation) && Intact((byte*)Pointer + _size);

        private static bool Intact(byte* band)
        {
            for (int i = 0; i < GuardBytes; i++)
                if (band[i] != Guard) return false;
            return true;
        }
    }
}
