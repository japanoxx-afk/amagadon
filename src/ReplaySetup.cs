using System;
using System.IO;
using System.Text;

namespace Amagadon {
    // Format 4 start state. Instead of a saved game, the replay keeps the
    // values that the original match initializer (0x403180 -> 0x402740) reads
    // before it builds a match: the slot table, the map path, the campaign
    // selection and the seeds. Playback writes them back at the main menu and
    // lets the game run its own state 3 loader in a new process, so no unit or
    // AI structure is ever copied between processes.
    public sealed class ReplaySetup {
        public const string FileName="setup.bin";
        public const int MaxLength=4096;
        const string Magic="AGSETUP1";
        const int Slots=0x513c60,MapPath=0x507930,Music=0x504b68,Multiplayer=0x513ed4;
        // Fixed list: a replay file can never choose where the launcher writes.
        internal static readonly int[][] Ranges={
            new[]{Slots,0x280},      // lobby slot kinds, names, race/team, local identity, mode flags
            new[]{MapPath,0x100},    // 0x4699b0 map path
            new[]{Music,0x102},      // match music path, campaign mission (0x504c68) and flag (0x504c69)
            new[]{0x504f72,1},       // 1 skirmish, 2 campaign
            new[]{0x4e7270,1},       // local player
            new[]{0x50be8c,2}        // session seed word (multiplayer only; kept for the record)
        };
        public byte[][] Data;
        // CRT rand state before the loader runs, and the arguments the loader
        // passed to the engine seed (0x4a3c90) and srand (0x4bffe3).
        public uint CrtState,EngineSeed,CrtSeed,SeedFlags;

        public bool IsMultiplayer {get {return BitConverter.ToInt32(Data[0],Multiplayer-Slots)==1;}}
        public bool IsCampaign {get {return Data[2][0x101]!=0;}}
        public string MapName {get {
            if(IsCampaign)return null;
            int end=Array.IndexOf(Data[1],(byte)0);if(end<=0)return null;
            return Encoding.Default.GetString(Data[1],0,end);
        }}
        public byte[] Serialize() {
            using(var memory=new MemoryStream()) using(var writer=new BinaryWriter(memory)) {
                writer.Write(Encoding.ASCII.GetBytes(Magic));writer.Write(Ranges.Length);
                for(int i=0;i<Ranges.Length;i++) {
                    if(Data[i]==null || Data[i].Length!=Ranges[i][1])throw new IOException("리플레이 시작 설정 크기가 올바르지 않습니다.");
                    writer.Write(Ranges[i][0]);writer.Write(Ranges[i][1]);writer.Write(Data[i]);
                }
                writer.Write(CrtState);writer.Write(EngineSeed);writer.Write(CrtSeed);writer.Write(SeedFlags);
                writer.Flush();return memory.ToArray();
            }
        }
        public static ReplaySetup Parse(byte[] bytes) {
            if(bytes==null || bytes.Length>MaxLength)throw new IOException("리플레이 시작 설정이 올바르지 않습니다.");
            try {
                using(var reader=new BinaryReader(new MemoryStream(bytes))) {
                    if(Encoding.ASCII.GetString(reader.ReadBytes(8))!=Magic || reader.ReadInt32()!=Ranges.Length)throw new IOException("리플레이 시작 설정 헤더가 다릅니다.");
                    var setup=new ReplaySetup {Data=new byte[Ranges.Length][]};
                    for(int i=0;i<Ranges.Length;i++) {
                        if(reader.ReadInt32()!=Ranges[i][0] || reader.ReadInt32()!=Ranges[i][1])throw new IOException("리플레이 시작 설정 범위가 다릅니다.");
                        setup.Data[i]=reader.ReadBytes(Ranges[i][1]);
                        if(setup.Data[i].Length!=Ranges[i][1])throw new IOException("리플레이 시작 설정이 잘렸습니다.");
                    }
                    setup.CrtState=reader.ReadUInt32();setup.EngineSeed=reader.ReadUInt32();setup.CrtSeed=reader.ReadUInt32();setup.SeedFlags=reader.ReadUInt32();
                    if(reader.BaseStream.Position!=reader.BaseStream.Length)throw new IOException("리플레이 시작 설정 뒤에 알 수 없는 데이터가 있습니다.");
                    setup.Validate();return setup;
                }
            } catch(EndOfStreamException) {throw new IOException("리플레이 시작 설정이 잘렸습니다.");}
        }
        public void Validate() {
            if(IsMultiplayer)throw new IOException("멀티플레이 시작 설정은 아직 재생할 수 없습니다.");
            if(Array.IndexOf(Data[1],(byte)0)<0 || Array.IndexOf(Data[2],(byte)0,0,0x100)<0)throw new IOException("리플레이 시작 설정의 경로가 끝나지 않습니다.");
            if(Data[3][0]>2)throw new IOException("리플레이 시작 설정의 경기 종류가 올바르지 않습니다.");
            // 0x4a3c90 receives (tick+1)%100; the index register holds 0..250.
            if((SeedFlags&~3u)!=0 || ((SeedFlags&1)!=0 && EngineSeed>250))throw new IOException("리플레이 시작 난수 값이 올바르지 않습니다.");
        }
    }
}
