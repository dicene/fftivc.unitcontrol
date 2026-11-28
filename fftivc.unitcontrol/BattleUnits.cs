namespace fftivc.unitcontrol
{
    internal static class BattleUnits
    {
        public const int Capacity = 21;
        public const int Stride = 0x200;
        public const int OffsetSpriteSet = 0x00;
        public const int OffsetIndex = 0x01;
        public const int OffsetJob = 0x03;
        public const int OffsetFlags2 = 0x05;
        public const int OffsetFlags1 = 0x06;
        public const int OffsetFlags2Mirror = 0x1EE;
        public const byte EmptyIndex = 0xFF;
        public const byte Flags2EnemyMask = 0x30;
        public const byte Flags2HumanControl = 0x08;
        public const byte Flags1GuestMask = 0x01;
    }
}
