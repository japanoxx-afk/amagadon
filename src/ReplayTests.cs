using System;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Text;

namespace Amagadon {
    static class ReplayTests {
        static void Check(bool result,string message) {if(!result)throw new Exception("Replay test: "+message);}
        static void Event(BinaryWriter writer,int kind,int size) {writer.Write(kind);writer.Write(0U);writer.Write(0U);writer.Write(size);writer.Write(new byte[size]);}
        public static void ArchiveRun(string source,string game) {
            string root=Path.Combine(Path.GetTempPath(),"AmagadonReplayVerify-"+Guid.NewGuid().ToString("N"));
            try {
                var info=ReplayFiles.Unpack(source,root);ReplayFiles.CheckGame(info,game,Path.Combine(game,NativePatch.FileName));
                Core.Log("REPLAY ARCHIVE VERIFY PASS frames="+info.Frames+" version="+info.Version+"; file structure and game hashes checked; no gameplay launched");
            } finally {if(Directory.Exists(root))Directory.Delete(root,true);}
        }
        // Pure observer-control math: client->game mapping, original minimap tile
        // conversion (0x4080A0 scale rule), camera clamp and wheel accumulation.
        public static void ObserverControls() {
            int gx,gy;
            Check(ReplaySession.ToGame(3839,2159,3840,2160,false,out gx,out gy) && gx==1023 && gy==767,"stretch corner");
            Check(ReplaySession.ToGame(1920,1080,3840,2160,false,out gx,out gy) && gx==512 && gy==384,"stretch centre");
            Check(!ReplaySession.ToGame(100,1080,3840,2160,true,out gx,out gy),"letterbox bar is outside the game");
            Check(ReplaySession.ToGame(1920,1080,3840,2160,true,out gx,out gy) && gx==512 && gy==384,"letterbox centre");
            int tx,ty;int[] rect={16,600,144,728};
            Check(ReplaySession.MinimapTile(80,664,rect,1,out tx,out ty) && tx==64 && ty==64,"minimap x1");
            Check(ReplaySession.MinimapTile(80,664,rect,0,out tx,out ty) && tx==32 && ty==32,"minimap half scale");
            Check(ReplaySession.MinimapTile(80,664,rect,3,out tx,out ty) && tx==128 && ty==128,"minimap double scale");
            Check(!ReplaySession.MinimapTile(144,664,rect,1,out tx,out ty) && !ReplaySession.MinimapTile(15,664,rect,1,out tx,out ty),"minimap edges exclusive/inclusive");
            Check(ReplaySession.Clamp(-5,128,32)==0 && ReplaySession.Clamp(200,128,32)==96 && ReplaySession.Clamp(40,128,32)==40 && ReplaySession.Clamp(3,20,32)==0,"camera clamp");
            var wheel=ObserverWheelProbe.Create();wheel.Add(0x20a,120);wheel.Add(0x20a,-240);wheel.Add(0x20e,120);wheel.Add(0x200,999);
            int v,h;wheel.Take(out v,out h);Check(v==-120 && h==120,"wheel accumulation");wheel.Take(out v,out h);Check(v==0 && h==0,"wheel drained");
            Core.Log("REPLAY OBSERVER CONTROLS PASS: mapping, minimap tile, clamp, wheel");
        }
        public static void ProcessRoundTrip(string fixture) {
            ObserverControls();
            string root=Path.Combine(Path.GetTempPath(),"AmagadonReplayProcess-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            try {
                File.WriteAllText(Path.Combine(root,"Armageddon.MFP"),"fixture-data");File.WriteAllText(Path.Combine(root,"Armageddon.HED"),"fixture-index");
                string archive;
                using(var recording=new ReplaySession(root,fixture,null,true)) {recording.Run();Check(recording.ChildExitCode==0,"native recording simulation");archive=recording.CreatedReplay;Check(archive!=null && File.Exists(archive),"child recording completed: "+recording.Result);}
                using(var playback=new ReplaySession(root,fixture,archive,true)) {playback.Run();Check(playback.ChildExitCode==0,"native playback simulation");Check(playback.Result=="리플레이 재생을 완료했습니다.","child playback completed: "+playback.Result);}
                string changed=Path.Combine(root,"changed");var info=ReplayFiles.Unpack(archive,changed);Check(info.Format==2,"new recording stores engine RNG format");
                byte[] commands=File.ReadAllBytes(Path.Combine(changed,"commands.bin"));commands[16]^=0x40;
                File.WriteAllBytes(Path.Combine(changed,"commands.bin"),commands);
                string divergent=Path.Combine(root,"divergent.agr");ReplayFiles.Pack(changed,divergent,info);
                using(var playback=new ReplaySession(root,fixture,divergent,true)) {playback.Run();Check(playback.ChildExitCode==0xe001,"desync fail-stop exit");Check(playback.Result.Contains("유닛 위치"),"desync reported");}
                using(var stopped=new ReplaySession(root,fixture,archive,true)) {stopped.RequestStop();stopped.Run();Check(stopped.Result=="리플레이 재생을 중단했습니다.","explicit playback cancellation");}
                string legacyArchive;
                using(var recording=new ReplaySession(root,fixture,null,true,false)) {recording.Run();Check(recording.ChildExitCode==0,"polling recording exit race");legacyArchive=recording.CreatedReplay;Check(legacyArchive!=null,"polling archive completed");}
                using(var playback=new ReplaySession(root,fixture,legacyArchive,true,false)) {playback.Run();Check(playback.ChildExitCode==0 && playback.Result=="리플레이 재생을 완료했습니다.","polling playback exit race");}
                Core.Log("REPLAY PROCESS TEST PASS: kernel events and legacy polling, suspended child activation, snapshot, keyboard/mouse/RNG/command transport, archive finalization, playback, canonical world result");
            } finally {Directory.Delete(root,true);}
        }
        static ReplaySetup SampleSetup() {
            var setup=new ReplaySetup {Data=new byte[ReplaySetup.Ranges.Length][],CrtState=0x1234567,EngineSeed=57,CrtSeed=987654,SeedFlags=3};
            for(int i=0;i<ReplaySetup.Ranges.Length;i++)setup.Data[i]=new byte[ReplaySetup.Ranges[i][1]];
            byte[] map=Encoding.ASCII.GetBytes("Map\\sample.map");Buffer.BlockCopy(map,0,setup.Data[1],0,map.Length);
            setup.Data[0][4]=1;setup.Data[0][5]=2;setup.Data[3][0]=1;setup.Data[4][0]=1;
            return setup;
        }
        static bool Rejects(Action action) {try {action();}catch(IOException){return true;}return false;}
        // Format 4: start setup instead of a saved game.
        static void SetupFormat(string root) {
            var setup=SampleSetup();byte[] bytes=setup.Serialize();
            var parsed=ReplaySetup.Parse(bytes);
            Check(parsed.MapName=="Map\\sample.map" && !parsed.IsCampaign && !parsed.IsMultiplayer && parsed.CrtState==0x1234567 && parsed.EngineSeed==57 && parsed.CrtSeed==987654 && parsed.SeedFlags==3,"setup round trip");
            for(int i=0;i<ReplaySetup.Ranges.Length;i++)Check(parsed.Data[i].SequenceEqual(setup.Data[i]),"setup range "+i);
            Check(parsed.Serialize().SequenceEqual(bytes),"setup serialization is stable");
            var campaign=SampleSetup();campaign.Data[2][0x101]=1;campaign.Data[2][0x100]=3;campaign.Data[3][0]=2;
            Check(ReplaySetup.Parse(campaign.Serialize()).IsCampaign && ReplaySetup.Parse(campaign.Serialize()).MapName==null,"campaign setup has no user map");
            var multiplayer=SampleSetup();multiplayer.Data[0][0x513ed4-0x513c60]=1;
            Check(Rejects(()=>ReplaySetup.Parse(multiplayer.Serialize())),"multiplayer setup rejected");
            var seed=SampleSetup();seed.EngineSeed=251;Check(Rejects(()=>ReplaySetup.Parse(seed.Serialize())),"engine seed bounds");
            seed=SampleSetup();seed.SeedFlags=4;Check(Rejects(()=>ReplaySetup.Parse(seed.Serialize())),"unknown seed flags");
            var path=SampleSetup();for(int i=0;i<path.Data[1].Length;i++)path.Data[1][i]=65;Check(Rejects(()=>ReplaySetup.Parse(path.Serialize())),"unterminated map path");
            Check(Rejects(()=>ReplaySetup.Parse(bytes.Take(bytes.Length-1).ToArray())),"truncated setup");
            Check(Rejects(()=>ReplaySetup.Parse(bytes.Concat(new byte[]{0}).ToArray())),"trailing setup data");
            byte[] moved=(byte[])bytes.Clone();moved[12]^=4;Check(Rejects(()=>ReplaySetup.Parse(moved)),"setup cannot choose a write address");
            byte[] resized=(byte[])bytes.Clone();resized[16]^=1;Check(Rejects(()=>ReplaySetup.Parse(resized)),"setup cannot choose a write length");
            Check(Rejects(()=>ReplaySetup.Parse(new byte[ReplaySetup.MaxLength+1])),"setup size bound");
            int total=0;for(int i=0;i<ReplaySetup.Ranges.Length;i++) {
                total+=ReplaySetup.Ranges[i][1];
                for(int j=0;j<i;j++)Check(ReplaySetup.Ranges[i][0]>=ReplaySetup.Ranges[j][0]+ReplaySetup.Ranges[j][1] || ReplaySetup.Ranges[j][0]>=ReplaySetup.Ranges[i][0]+ReplaySetup.Ranges[i][1],"setup ranges do not overlap");
            }
            Check(total+64<ReplaySetup.MaxLength,"setup fits its bound");

            string recording=Path.Combine(root,"setup-record");Directory.CreateDirectory(recording);
            File.WriteAllBytes(Path.Combine(recording,ReplaySetup.FileName),bytes);
            using(var writer=new BinaryWriter(File.Create(Path.Combine(recording,"commands.bin")))) {
                writer.Write(Encoding.ASCII.GetBytes("AGRPL001"));Event(writer,1,2080);Event(writer,2,72);Event(writer,3,1612);Event(writer,0,0);
            }
            var info=new ReplayInfo {Format=ReplayFiles.CurrentFormat,Frames=1,Complete=true,ExecutableHash="test",DataHash="test",IndexHash="test",MapName=parsed.MapName};
            string archive=Path.Combine(root,"setup.agr");ReplayFiles.Pack(recording,archive,info);
            string restoredRoot=Path.Combine(root,"setup-restored");var restored=ReplayFiles.Unpack(archive,restoredRoot);
            Check(restored.Format==4 && restored.Frames==1 && File.Exists(Path.Combine(restoredRoot,ReplaySetup.FileName)) && !File.Exists(Path.Combine(restoredRoot,"start.sav")),"format 4 archive round trip");
            Check(ReplayFiles.Inspect(archive).Format==4,"format 4 listed");
            using(var stream=File.Open(archive,FileMode.Open,FileAccess.ReadWrite))using(var zip=new ZipArchive(stream,ZipArchiveMode.Update)) {
                zip.GetEntry(ReplaySetup.FileName).Delete();using(var output=zip.CreateEntry(ReplaySetup.FileName).Open())output.Write(multiplayer.Serialize(),0,bytes.Length);
            }
            Check(Rejects(()=>ReplayFiles.Unpack(archive,Path.Combine(root,"setup-tampered"))),"format 4 setup checksum");
            // A saved-game archive relabelled as format 4, and an unknown newer format, are refused.
            string old=Path.Combine(root,"setup-old");Directory.CreateDirectory(old);
            File.WriteAllBytes(Path.Combine(old,"start.sav"),new byte[1024]);File.Copy(Path.Combine(recording,"commands.bin"),Path.Combine(old,"commands.bin"));
            var oldInfo=new ReplayInfo {Format=3,Frames=1,Complete=true,ExecutableHash="test",DataHash="test",IndexHash="test"};
            string relabelled=Path.Combine(root,"relabelled.agr");ReplayFiles.Pack(old,relabelled,oldInfo);
            Check(ReplayFiles.Unpack(relabelled,Path.Combine(root,"setup-old-restored")).Format==3,"format 3 archive still accepted");
            using(var stream=File.Open(relabelled,FileMode.Open,FileAccess.ReadWrite))using(var zip=new ZipArchive(stream,ZipArchiveMode.Update)) {
                oldInfo.Format=4;zip.GetEntry("manifest.json").Delete();using(var output=new StreamWriter(zip.CreateEntry("manifest.json").Open()))output.Write(Core.Json.Serialize(oldInfo));
            }
            Check(Rejects(()=>ReplayFiles.Unpack(relabelled,Path.Combine(root,"setup-relabelled"))),"format 4 requires a setup start");
            using(var stream=File.Open(relabelled,FileMode.Open,FileAccess.ReadWrite))using(var zip=new ZipArchive(stream,ZipArchiveMode.Update)) {
                oldInfo.Format=5;zip.GetEntry("manifest.json").Delete();using(var output=new StreamWriter(zip.CreateEntry("manifest.json").Open()))output.Write(Core.Json.Serialize(oldInfo));
            }
            Check(Rejects(()=>ReplayFiles.Unpack(relabelled,Path.Combine(root,"setup-future"))) && Rejects(()=>ReplayFiles.Inspect(relabelled)),"newer format refused");

            byte[] code=NetworkGuard.Hex(ReplayStart.Code);
            Check(code.Length>64 && ReplayStart.Address>=0x2335400 && ReplayStart.Address+code.Length+16<=0x2338d00,"start runtime stays inside unused patch code space");
            Check(ReplayStart.Armed>=0x233a030 && ReplayStart.SeedFlags+4<=0x233a040,"start runtime uses spare mailbox slots");
            foreach(var site in ReplayStart.Sites)Check((site[1].Length==10 || site[1].Length==12) && site[2].Length==site[1].Length && site[1]!=site[2],"start runtime site "+site[0]);
            Core.Log("REPLAY SETUP TEST PASS: setup round trip and bounds, format 4 archive, start runtime layout");
        }
        public static void Run() {
            string root=Path.Combine(Path.GetTempPath(),"AmagadonReplay-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            try {
                string recording=Path.Combine(root,"record");Directory.CreateDirectory(recording);
                File.WriteAllBytes(Path.Combine(recording,"start.sav"),new byte[1024]);
                using(var writer=new BinaryWriter(File.Create(Path.Combine(recording,"commands.bin")))) {
                    writer.Write(Encoding.ASCII.GetBytes("AGRPL001"));
                    Event(writer,1,2072);Event(writer,2,64);Event(writer,3,1408);
                    Event(writer,1,2072);Event(writer,2,64);Event(writer,3,1408);Event(writer,0,0);
                }
                var info=new ReplayInfo {Frames=2,Complete=true,ExecutableHash="test",DataHash="test",IndexHash="test"};
                string archive=Path.Combine(root,"match.agr");ReplayFiles.Pack(recording,archive,info);
                var restored=ReplayFiles.Unpack(archive,Path.Combine(root,"restored"));Check(restored.Frames==2,"round trip");
                Check(ReplayFiles.Inspect(archive).Frames==2,"list metadata round trip");
                byte[] selectionState=new byte[SelectionRuntime.StateSize];
                Buffer.BlockCopy(BitConverter.GetBytes(65),0,selectionState,4,4);
                for(int id=0;id<65;id++)Buffer.BlockCopy(BitConverter.GetBytes((ushort)id),0,selectionState,0x2000+id*2,2);
                File.WriteAllBytes(Path.Combine(recording,"selection.bin"),selectionState);
                info.ControlsVersion=SelectionRuntime.Protocol;
                string extended=Path.Combine(root,"extended.agr");ReplayFiles.Pack(recording,extended,info);
                string extendedRoot=Path.Combine(root,"extended");var extendedInfo=ReplayFiles.Unpack(extended,extendedRoot);
                Check(extendedInfo.ControlsVersion==1 && Core.Hash(Path.Combine(extendedRoot,"selection.bin"))==info.SelectionHash,"extended selection replay round trip");
                bool badSelection=false;byte[] badState=(byte[])selectionState.Clone();badState[0x2002]=0;
                try {SelectionRuntime.ValidateState(badState);}catch(IOException){badSelection=true;}Check(badSelection,"duplicate selection rejected");
                badSelection=false;Buffer.BlockCopy(BitConverter.GetBytes(1701),0,badState,4,4);
                try {SelectionRuntime.ValidateState(badState);}catch(IOException){badSelection=true;}Check(badSelection,"selection count bounds");
                using(var stream=File.Open(extended,FileMode.Open,FileAccess.ReadWrite))using(var zip=new ZipArchive(stream,ZipArchiveMode.Update)) {
                    zip.GetEntry("selection.bin").Delete();using(var output=zip.CreateEntry("selection.bin").Open())output.WriteByte(0);
                }
                badSelection=false;try {ReplayFiles.Unpack(extended,Path.Combine(root,"badSelection"));}catch(IOException){badSelection=true;}Check(badSelection,"selection archive corruption rejected");
                info.ControlsVersion=0;
                string peek=Path.Combine(root,"peek.bin");
                using(var writer=new BinaryWriter(File.Create(peek))) {writer.Write(Encoding.ASCII.GetBytes("AGRPL001"));Event(writer,1,2072);Event(writer,2,64);writer.Write(3);writer.Write(0U);writer.Write(0U);writer.Write(1408);var packet=new byte[1408];packet[64]=0x7a;writer.Write(packet);Event(writer,0,0);}
                using(var input=new ReplayReader(peek)) {var packet=input.PreviousFinalPacket();Check(packet!=null && packet.Length==64 && packet[0]==0x7a,"resolved packet lookahead");Check(input.Next().Kind==1 && input.Next().Kind==2 && input.Next().Kind==3,"lookahead preserves event cursor");Check(input.PreviousFinalPacket()==null,"final frame lookahead terminates");}
                bool rejected=false;try {ReplayFiles.CheckGame(restored,root,Path.Combine(recording,"start.sav"));}catch(IOException){rejected=true;}Check(rejected,"different build rejected");
                Check(ReplayFiles.MapPath(root,"..\\outside.map")==null,"map traversal");Check(ReplayFiles.MapPath(root,"C:\\outside.map")==null,"absolute map path");
                string invalid=Path.Combine(root,"invalid.bin");
                using(var writer=new BinaryWriter(File.Create(invalid))) {writer.Write(Encoding.ASCII.GetBytes("AGRPL001"));Event(writer,1,12);}
                rejected=false;try {using(var reader=new ReplayReader(invalid))reader.Validate(1);}catch(IOException){rejected=true;}Check(rejected,"wrong payload size");
                using(var writer=new BinaryWriter(File.Create(invalid))) {writer.Write(Encoding.ASCII.GetBytes("AGRPL001"));Event(writer,3,1408);Event(writer,0,0);}
                rejected=false;try {using(var reader=new ReplayReader(invalid))reader.Validate(1);}catch(IOException){rejected=true;}Check(rejected,"out of order commands");
                using(var writer=new BinaryWriter(File.Create(invalid))) {writer.Write(Encoding.ASCII.GetBytes("AGRPL001"));Event(writer,1,2072);}
                rejected=false;try {using(var reader=new ReplayReader(invalid))reader.Validate(1);}catch(IOException){rejected=true;}Check(rejected,"incomplete journal");
                string rng=Path.Combine(root,"rng.bin");
                using(var writer=new BinaryWriter(File.Create(rng))) {writer.Write(Encoding.ASCII.GetBytes("AGRPL001"));Event(writer,1,2080);Event(writer,2,72);Event(writer,3,1416);Event(writer,0,0);}
                using(var input=new ReplayReader(rng,2))input.Validate(1);
                string finalCommands=Path.Combine(root,"final-commands.bin");
                using(var writer=new BinaryWriter(File.Create(finalCommands))) {writer.Write(Encoding.ASCII.GetBytes("AGRPL001"));Event(writer,1,2080);Event(writer,2,72);Event(writer,3,1612);Event(writer,0,0);}
                using(var input=new ReplayReader(finalCommands,3))input.Validate(1);
                rejected=false;try {using(var input=new ReplayReader(finalCommands,2))input.Validate(1);}catch(IOException){rejected=true;}Check(rejected,"final command format cannot be read as pre-input packets");
                using(var stream=File.Open(rng,FileMode.Open,FileAccess.Write)) {stream.Position=8+16+2080-8;stream.Write(BitConverter.GetBytes(251U),0,4);}
                rejected=false;try {using(var input=new ReplayReader(rng,2))input.Validate(1);}catch(IOException){rejected=true;}Check(rejected,"engine RNG index bounds");
                rejected=false;try {using(var input=new ReplayReader(rng,1))input.Validate(1);}catch(IOException){rejected=true;}Check(rejected,"format and payload binding");
                string malicious=Path.Combine(root,"traversal.agr");
                using(var stream=File.Create(malicious))using(var zip=new ZipArchive(stream,ZipArchiveMode.Create)) {
                    zip.CreateEntry("../outside");zip.CreateEntry("start.sav");zip.CreateEntry("commands.bin");
                }
                rejected=false;try {ReplayFiles.Unpack(malicious,Path.Combine(root,"bad"));}catch(IOException){rejected=true;}Check(rejected,"archive traversal");Check(!File.Exists(Path.Combine(root,"outside")),"no escaped output");
                File.AppendAllText(Path.Combine(recording,"start.sav"),"tamper");
                using(var stream=File.Open(archive,FileMode.Open,FileAccess.ReadWrite))using(var zip=new ZipArchive(stream,ZipArchiveMode.Update)) {
                    zip.GetEntry("start.sav").Delete();using(var output=zip.CreateEntry("start.sav").Open())output.WriteByte(7);
                }
                rejected=false;try {ReplayFiles.Unpack(archive,Path.Combine(root,"corrupt"));}catch(IOException){rejected=true;}Check(rejected,"checksum corruption");
                using(var input=new MemoryStream(new byte[33]))using(var output=new MemoryStream()) {rejected=false;try {ReplayFiles.CopyBounded(input,output,32);}catch(IOException){rejected=true;}Check(rejected,"decompression cap");}
                SetupFormat(root);
                Core.Log("REPLAY TEST PASS: round trip, build binding, sizes, command order, completion, traversal, corruption, decompression bounds");
            } finally {Directory.Delete(root,true);}
        }
    }
}
