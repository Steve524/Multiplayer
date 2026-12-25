using System;
using System.Text;

namespace Multiplayer.Common
{
    public class ByteReader
    {
        const int DefaultMaxStringLen = 32767;

        private readonly byte[] array;
        public object? context;

        public int Length => array.Length;
        public int Position { get; private set; }
        public int Left => Length - Position;

        public ByteReader(byte[] array)
        {
            this.array = array;
        }

        public virtual byte PeekByte() => array[Position];

        public virtual byte ReadByte() => array[IncrementIndex(1)];

        public virtual sbyte ReadSByte() => (sbyte)array[IncrementIndex(1)];

        public virtual short ReadShort() => BitConverter.ToInt16(array, IncrementIndex(2));

        public virtual ushort ReadUShort() => BitConverter.ToUInt16(array, IncrementIndex(2));

        public virtual int ReadInt32() => BitConverter.ToInt32(array, IncrementIndex(4));

        public virtual uint ReadUInt32() => BitConverter.ToUInt32(array, IncrementIndex(4));

        public virtual long ReadLong() => BitConverter.ToInt64(array, IncrementIndex(8));

        public virtual ulong ReadULong() => BitConverter.ToUInt64(array, IncrementIndex(8));

        public virtual float ReadFloat() => BitConverter.ToSingle(array, IncrementIndex(4));

        public virtual double ReadDouble() => BitConverter.ToDouble(array, IncrementIndex(8));

        public virtual bool ReadBool() => BitConverter.ToBoolean(array, IncrementIndex(1));

        public virtual string? ReadStringNullable(int maxLen = DefaultMaxStringLen)
        {
            int bytes = ReadInt32();
            if (bytes == -1) return null;

            if (bytes < -1)
                throw new ReaderException($"String byte length ({bytes}<-1)");
            if (bytes > maxLen)
                throw new ReaderException($"String too long ({bytes}>{maxLen})");

            return Encoding.UTF8.GetString(array, IncrementIndex(bytes), bytes);
        }

        public virtual string ReadString(int maxLen = DefaultMaxStringLen)
        {
            int bytes = ReadInt32();

            if (bytes < 0)
                throw new ReaderException($"String byte length ({bytes}<0)");
            if (bytes > maxLen)
                throw new ReaderException($"String too long ({bytes}>{maxLen})");

            return Encoding.UTF8.GetString(array, IncrementIndex(bytes), bytes);
        }

        public virtual byte[] ReadRaw(int len)
        {
            return array.SubArray(IncrementIndex(len), len);
        }

        public virtual byte[]? ReadPrefixedBytes(int maxLen = int.MaxValue)
        {
            int len = ReadInt32();
            if (len == -1) return null;

            if (len < -1)
                throw new ReaderException($"Byte array length ({len}<-1)");
            if (len > maxLen)
                throw new ReaderException($"Byte array too long ({len}>{maxLen})");

            return ReadRaw(len);
        }

        public virtual int[] ReadPrefixedInts(int maxLen = int.MaxValue)
        {
            int len = ReadCount(sizeof(int));
            if (len > maxLen)
                throw new ReaderException($"Int array too long ({len}>{maxLen})");

            int[] result = new int[len];
            for (int i = 0; i < len; i++)
                result[i] = ReadInt32();

            return result;
        }

        public virtual uint[] ReadPrefixedUInts()
        {
            int len = ReadCount(sizeof(uint));
            uint[] result = new uint[len];
            for (int i = 0; i < len; i++)
                result[i] = ReadUInt32();
            return result;
        }

        public virtual ulong[] ReadPrefixedULongs()
        {
            int len = ReadCount(sizeof(ulong));
            ulong[] result = new ulong[len];
            for (int i = 0; i < len; i++) {
                result[i] = ReadULong();
            }
            return result;
        }

        public virtual string?[] ReadPrefixedStrings()
        {
            int len = ReadCount(sizeof(int)); // Every string has at least its length
            string?[] result = new string[len];
            for (int i = 0; i < len; i++)
                result[i] = ReadString();
            return result;
        }

        public virtual T ReadEnum<T>() where T : Enum
        {
            Type type = Enum.GetUnderlyingType(typeof(T));

            if (type == typeof(byte))
            {
                return (T)Enum.ToObject(typeof(T), ReadByte());
            }
            else if (type == typeof(sbyte))
            {
                return (T)Enum.ToObject(typeof(T), ReadSByte());
            }
            else if (type == typeof(short))
            {
                return (T)Enum.ToObject(typeof(T), ReadShort());
            }
            else if (type == typeof(ushort))
            {
                return (T)Enum.ToObject(typeof(T), ReadUShort());
            }
            else if (type == typeof(int))
            {
                return (T)Enum.ToObject(typeof(T), ReadInt32());
            }
            else if (type == typeof(uint))
            {
                return (T)Enum.ToObject(typeof(T), ReadUInt32());
            }
            else if (type == typeof(long) || type == typeof(IntPtr))
            {
                return (T)Enum.ToObject(typeof(T), ReadLong());
            }
            else if (type == typeof(ulong) || type == typeof(UIntPtr))
            {
                return (T)Enum.ToObject(typeof(T), ReadULong());
            }
            else
            {
                // This should never happen
                throw new ReaderException($"Enum type unknown ({type})");
            }
        }

        /// Reads the length of a list whose elements take at least the given size. Checked before the caller allocates.
        private int ReadCount(int minElementSize)
        {
            int count = ReadInt32();
            if (count < 0 || count > Left / minElementSize)
                throw new ReaderException($"List length {count} doesn't fit in the remaining {Left} bytes");
            return count;
        }

        // Every read goes through here. A length from the network can't be trusted, so check it before it's used.
        private int IncrementIndex(int size)
        {
            if (size < 0 || size > Left)
                throw new ReaderException($"Tried to read {size} bytes with {Left} remaining");

            int i = Position;
            Position += size;
            return i;
        }

        public void Seek(int position)
        {
            Position = position;
        }

        internal byte[] GetBuffer()
        {
            return array;
        }
    }

    public class ReaderException(string msg) : Exception(msg);

}
