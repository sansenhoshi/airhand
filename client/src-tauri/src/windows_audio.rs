//! WinUI controller sound: encoded Opus stays native, decoded stereo PCM goes
//! straight to a shared-mode WASAPI stream. No browser or C# PCM transport.
use std::{collections::VecDeque,sync::{Arc,atomic::{AtomicBool,AtomicU32,Ordering},mpsc::{self,SyncSender}},time::{Duration,Instant}};
use airhand_proto::media::{self,AudioHeader};
use anyhow::{Result,Context};
use windows::Win32::{Media::Audio::*,System::Com::{CoInitializeEx,CoUninitialize,CoCreateInstance,CoTaskMemFree,COINIT_MULTITHREADED,CLSCTX_ALL}};
use serde_json::{Value,json};
use airhand_link::controller::{ControllerService,Command};
use std::sync::Weak;

pub(crate) struct Microphone { shared:Arc<MicShared>,wake:SyncSender<()> }
struct MicShared { stop:AtomicBool,wanted:AtomicBool,remote_ready:AtomicBool }
impl Microphone {
    pub fn new(service:Weak<ControllerService>,sid:Arc<AtomicU32>,report:Arc<dyn Fn(Value)+Send+Sync>)->Result<Arc<Self>>{
        let shared=Arc::new(MicShared{stop:AtomicBool::new(false),wanted:AtomicBool::new(false),remote_ready:AtomicBool::new(false)});
        let flags=shared.clone();let (wake,rx)=mpsc::sync_channel(1);
        std::thread::Builder::new().name("airhand-winui-microphone".into()).spawn(move||{
            let com=unsafe{CoInitializeEx(None,COINIT_MULTITHREADED)};
            if com.is_err(){report(json!({"type":"micCapture","enabled":false,"error":"COM initialization failed"}));return;}
            let mut source=None;let mut encoder=None;let mut queue=VecDeque::<f32>::new();let mut captured=Vec::new();let mut mono=vec![0f32;960];let mut encoded=vec![0u8;4000];
            let mut sequence=0u32;let mut anchor=None;let mut first=true;let mut last_device=Instant::now();
            while !flags.stop.load(Ordering::Acquire){
                if !flags.wanted.load(Ordering::Acquire)||!flags.remote_ready.load(Ordering::Acquire){
                    if source.is_some(){source=None;encoder=None;queue.clear();anchor=None;report(json!({"type":"micCapture","enabled":false,"error":null}));}
                    let _=rx.recv_timeout(Duration::from_millis(200));continue;
                }
                let result=(||->Result<()> {
                    if source.is_none(){
                        source=Some(crate::host::audio::wasapi::Loopback::microphone().context("open default microphone; check Windows microphone privacy permissions")?);
                        if !flags.wanted.load(Ordering::Acquire)||!flags.remote_ready.load(Ordering::Acquire)||flags.stop.load(Ordering::Acquire){source=None;return Ok(());}
                        let mut opus=opus::Encoder::new(48000,opus::Channels::Mono,opus::Application::Voip)?;opus.set_bitrate(opus::Bitrate::Bits(32000))?;
                        encoder=Some(opus);first=true;report(json!({"type":"micCapture","enabled":true,"error":null}));
                    }
                    let input=source.as_mut().unwrap();captured.clear();let timestamp=input.read(&mut captured)?;
                    if queue.is_empty()&&!captured.is_empty(){anchor=Some(timestamp.unwrap_or_else(||Instant::now().checked_sub(Duration::from_secs_f64(captured.len() as f64/96000.0)).unwrap_or_else(Instant::now)));}
                    queue.extend(&captured);
                    if queue.len()>19200 {let trim=queue.len()-5760;queue.drain(..trim);anchor=Instant::now().checked_sub(Duration::from_secs_f64(queue.len() as f64/96000.0));first=true;}
                    while queue.len()>=1920&&flags.wanted.load(Ordering::Acquire)&&flags.remote_ready.load(Ordering::Acquire)&&!flags.stop.load(Ordering::Acquire){
                        for value in &mut mono{*value=(queue.pop_front().unwrap()+queue.pop_front().unwrap())*0.5;}
                        let opus=encoder.as_mut().unwrap();let size=opus.encode_float(&mono,&mut encoded)?;
                        let when=anchor.unwrap_or_else(Instant::now);anchor=when.checked_add(Duration::from_millis(20));
                        let when=when.checked_sub(Duration::from_secs_f64(opus.get_lookahead()?.max(0) as f64/48000.0)).unwrap_or(when);
                        let mut packet=AudioHeader{seq:sequence,start:first,capture_us:crate::host::clock::us(when)}.encode().to_vec();packet.extend_from_slice(&encoded[..size]);
                        if let Some(controller)=service.upgrade(){let _=controller.mic(sid.load(Ordering::Acquire),bytes::Bytes::from(packet));}
                        sequence=sequence.wrapping_add(1);first=false;
                    }
                    if last_device.elapsed()>=Duration::from_secs(1){last_device=Instant::now();anyhow::ensure!(!input.default_changed(),"microphone endpoint changed or disconnected; enable microphone again to retry");}
                    Ok(())
                })();
                if let Err(error)=result {
                    flags.wanted.store(false,Ordering::Release);source=None;encoder=None;queue.clear();anchor=None;
                    if let Some(controller)=service.upgrade(){let _=controller.command(Command::Mic{sid:sid.load(Ordering::Acquire),enabled:false});}
                    report(json!({"type":"micCapture","enabled":false,"error":format!("{error:#}")}));
                }
                std::thread::sleep(Duration::from_millis(5));
            }
            drop(source);unsafe{CoUninitialize()};
        }).context("create microphone worker")?;
        Ok(Arc::new(Self{shared,wake}))
    }
    pub fn enabled(&self,value:bool){self.shared.wanted.store(value,Ordering::Release);let _=self.wake.try_send(());}
    pub fn remote_ready(&self,value:bool){self.shared.remote_ready.store(value,Ordering::Release);let _=self.wake.try_send(());}
    pub fn stop(&self){self.shared.stop.store(true,Ordering::Release);self.shared.wanted.store(false,Ordering::Release);let _=self.wake.try_send(());}
}
impl Drop for Microphone{fn drop(&mut self){self.stop();}}

pub(crate) struct AudioPlayer { shared:Arc<Shared>, tx:SyncSender<Vec<u8>> }
struct Shared { stop:AtomicBool,enabled:AtomicBool,volume:AtomicU32,input_drops:std::sync::atomic::AtomicU64 }
impl AudioPlayer {
    pub fn new(enabled:bool, report:Arc<dyn Fn(Value)+Send+Sync>)->Result<Arc<Self>>{
        let (tx,rx)=mpsc::sync_channel::<Vec<u8>>(32);
        let shared=Arc::new(Shared {stop:AtomicBool::new(false),enabled:AtomicBool::new(enabled),volume:AtomicU32::new(1f32.to_bits()),input_drops:0.into()});
        let state=shared.clone();
        std::thread::Builder::new().name("airhand-winui-audio".into()).spawn(move||{
            let com=unsafe{CoInitializeEx(None,COINIT_MULTITHREADED)};
            if com.is_err(){report(json!({"type":"audioState","ready":false,"error":"COM initialization failed"}));return;}
            let mut output:Option<Speaker>=None;let mut error=None;
            let mut pcm=match Playout::new(){Ok(p)=>p,Err(e)=>{report(json!({"type":"audioState","ready":false,"error":e.to_string()}));unsafe{CoUninitialize()};return;}};
            let mut retry=Instant::now();let mut last_report=Instant::now()-Duration::from_secs(2);let mut last_device=Instant::now();
            while !state.stop.load(Ordering::Acquire){
                let packet=rx.recv_timeout(if output.is_some(){Duration::from_millis(5)}else{Duration::from_millis(100)});
                let enabled=state.enabled.load(Ordering::Acquire);
                if !enabled {output=None;pcm.clear();while rx.try_recv().is_ok(){};}
                else {
                    if let Ok(packet)=packet {if !packet.is_empty(){pcm.push(&packet);}while let Ok(packet)=rx.try_recv(){if !packet.is_empty(){pcm.push(&packet);}}}
                    if output.is_none()&&pcm.has_audio()&&Instant::now()>=retry{
                        match Speaker::open(){Ok(s)=>{output=Some(s);error=None;last_report=Instant::now()-Duration::from_secs(2);},Err(e)=>{error=Some(format!("{e:#}"));retry=Instant::now()+Duration::from_secs(1);}}
                    }
                    if let Some(speaker)=&mut output {
                        let gain=f32::from_bits(state.volume.load(Ordering::Relaxed));
                        if let Err(e)=speaker.write(&mut pcm,gain){error=Some(format!("{e:#}"));output=None;retry=Instant::now()+Duration::from_millis(250);last_report=Instant::now()-Duration::from_secs(2);}
                    }
                    if last_device.elapsed()>=Duration::from_secs(2){last_device=Instant::now();if output.as_ref().is_some_and(|s|s.changed()){output=None;retry=Instant::now();}}
                }
                if last_report.elapsed()>=Duration::from_secs(1){last_report=Instant::now();report(json!({"type":"audioState","enabled":enabled,"volume":f32::from_bits(state.volume.load(Ordering::Relaxed)),"ready":output.is_some(),"error":error,
                    "packets":pcm.packets,"bufferedMs":pcm.queue.len() as f64/96.0,"targetMs":pcm.target_ms,"underruns":pcm.underruns,"skips":pcm.skips,
                    "buffering":pcm.buffering,"inputDrops":state.input_drops.load(Ordering::Relaxed),"sequenceGaps":pcm.sequence_gaps,
                    "lateOrDuplicate":pcm.late_or_duplicate,"decodeErrors":pcm.decode_errors,"deviceEmptyEvents":pcm.device_empty_events,
                    "deviceBufferFrames":output.as_ref().map(|s|s.capacity),"devicePaddingFrames":output.as_ref().map(|s|s.last_padding)}));}
            }
            drop(output);unsafe{CoUninitialize()};
        }).context("create native audio worker")?;
        Ok(Arc::new(Self {shared,tx}))
    }
    pub fn push(&self, packet: Vec<u8>) {
        if self.shared.enabled.load(Ordering::Acquire) && matches!(self.tx.try_send(packet), Err(mpsc::TrySendError::Full(_))) {
            self.shared.input_drops.fetch_add(1, Ordering::Relaxed);
        }
    }
    pub fn enabled(&self,on:bool){self.shared.enabled.store(on,Ordering::Release);let _=self.tx.try_send(Vec::new());}
    pub fn volume(&self,value:f32){self.shared.volume.store(if value.is_finite(){value.clamp(0.0,1.0)}else{1.0}.to_bits(),Ordering::Relaxed);}
    pub fn stop(&self){self.shared.stop.store(true,Ordering::Release);let _=self.tx.try_send(Vec::new());}
}
impl Drop for AudioPlayer {fn drop(&mut self){self.stop();}}

struct Playout {
    decoder:opus::Decoder,queue:VecDeque<f32>,scratch:Vec<f32>,last:Option<AudioHeader>,buffering:bool,
    target_ms:u32,underrun_pending:bool,underruns:u64,skips:u64,packets:u64,
    sequence_gaps:u64,late_or_duplicate:u64,decode_errors:u64,device_empty_events:u64,
    epoch:Instant,base:Option<f64>,last_late:Instant,last_decrease:Instant,
}
impl Playout {
    fn new()->Result<Self>{Ok(Self{decoder:opus::Decoder::new(48000,opus::Channels::Stereo)?,queue:VecDeque::with_capacity(48000),scratch:vec![0.0;11520],last:None,buffering:true,target_ms:60,underrun_pending:false,underruns:0,skips:0,packets:0,sequence_gaps:0,late_or_duplicate:0,decode_errors:0,device_empty_events:0,epoch:Instant::now(),base:None,last_late:Instant::now(),last_decrease:Instant::now()})}
    fn clear(&mut self){self.queue.clear();self.last=None;self.buffering=true;self.underrun_pending=false;self.base=None;}
    fn has_audio(&self)->bool{!self.queue.is_empty()}
    fn push(&mut self,packet:&[u8]){
        let (Some(header),Some(data))=(AudioHeader::decode(packet),media::payload(packet))else{return;};
        if let Some(last)=self.last {if header.capture_us<last.capture_us||(header.capture_us==last.capture_us&&header.seq.wrapping_sub(last.seq) as i32<=0){self.late_or_duplicate+=1;return;}}
        let now=Instant::now();let delta=self.epoch.elapsed().as_secs_f64()*1000.0-header.capture_us as f64/1000.0;
        let base=self.base.get_or_insert(delta);*base=base.min(delta);let late=(delta-*base).max(0.0);
        if late<=250.0&&late+30.0>f64::from(self.target_ms){self.target_ms=(late.ceil() as u32+30).clamp(40,400);self.last_late=now;}
        if self.underrun_pending{if !header.start{self.target_ms=(self.target_ms+20).min(400);self.last_late=now;}self.underrun_pending=false;}
        if now.duration_since(self.last_late)>Duration::from_secs(20)&&now.duration_since(self.last_decrease)>Duration::from_secs(2){self.target_ms=self.target_ms.saturating_sub(5).max(40);self.last_decrease=now;}
        if let Some(last) = self.last {
            let distance = header.seq.wrapping_sub(last.seq);
            if !header.start && (2..=i32::MAX as u32).contains(&distance) {
                let lost = distance - 1;
                self.sequence_gaps += u64::from(lost);
                if lost <= 3 { for _ in 0..lost { self.decode(&[]); } }
            }
        }
        self.decode(data);self.last=Some(header);self.packets+=1;
        let max=(self.target_ms as usize+150)*96;if self.queue.len()>max{let trim=self.queue.len()-self.target_ms as usize*96;self.queue.drain(..trim);self.skips+=1;}
    }
    fn decode(&mut self, packet: &[u8]) {
        let capacity = if packet.is_empty() { 1920 } else { self.scratch.len() };
        match self.decoder.decode_float(packet, &mut self.scratch[..capacity], false) {
            Ok(frames) => self.queue.extend(&self.scratch[..frames * 2]),
            Err(_) => self.decode_errors += 1,
        }
    }
    fn render_frames(&mut self, capacity: u32, padding: u32) -> u32 {
        let available = (self.queue.len() / 2) as u32;
        if self.buffering {
            if available < self.target_ms * 48 { return 0; }
            self.buffering = false;
        }
        if available == 0 && padding == 0 {
            self.buffering = true;
            self.underrun_pending = true;
            self.underruns += 1;
        }
        // Endpoint padding is playable audio too. Never fill its spare frames
        // with speculative silence while there is still audio in flight.
        capacity.saturating_sub(padding).min(available)
    }
    fn fill(&mut self, out: &mut [f32], gain: f32) {
        let count = out.len();
        for (sample, value) in out.iter_mut().zip(self.queue.drain(..count)) { *sample = value * gain; }
    }
}
struct Speaker {enumerator:IMMDeviceEnumerator,id:String,client:IAudioClient,render:IAudioRenderClient,capacity:u32,last_padding:u32,started:bool,data_submitted:bool}
impl Speaker {
    fn open()->Result<Self>{unsafe{
        let enumerator:IMMDeviceEnumerator=CoCreateInstance(&MMDeviceEnumerator,None,CLSCTX_ALL)?;
        let device=enumerator.GetDefaultAudioEndpoint(eRender,eConsole).context("no default playback device")?;
        let id=id(&device)?;let client:IAudioClient=device.Activate(CLSCTX_ALL,None)?;
        let format=WAVEFORMATEX{wFormatTag:3,nChannels:2,nSamplesPerSec:48000,nAvgBytesPerSec:384000,nBlockAlign:8,wBitsPerSample:32,cbSize:0};
        client.Initialize(AUDCLNT_SHAREMODE_SHARED,AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM|AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,500_000,0,&format,None).context("initialize 48 kHz stereo playback")?;
        let render:IAudioRenderClient=client.GetService()?;let capacity=client.GetBufferSize()?;
        Ok(Self{enumerator,id,client,render,capacity,last_padding:0,started:false,data_submitted:false})
    }}
    fn write(&mut self,pcm:&mut Playout,gain:f32)->Result<()>{unsafe{
        let padding = self.client.GetCurrentPadding()?;
        self.last_padding = padding;
        if padding == 0 && self.data_submitted {
            pcm.device_empty_events += 1;
            self.data_submitted = false;
        }
        let frames = pcm.render_frames(self.capacity, padding);
        if frames == 0 { return Ok(()); }
        let data=self.render.GetBuffer(frames)?;pcm.fill(std::slice::from_raw_parts_mut(data.cast::<f32>(),frames as usize*2),gain);
        self.render.ReleaseBuffer(frames,0)?;
        if !self.started { self.client.Start()?; self.started = true; }
        self.data_submitted = true;
        Ok(())
    }}
    fn changed(&self)->bool{unsafe{self.enumerator.GetDefaultAudioEndpoint(eRender,eConsole).ok().and_then(|device|id(&device).ok()).is_none_or(|now|now!=self.id)}}
}
impl Drop for Speaker {fn drop(&mut self){let _=unsafe{self.client.Stop()};}}
unsafe fn id(device:&IMMDevice)->Result<String>{unsafe{let raw=device.GetId()?;let result=raw.to_string();CoTaskMemFree(Some(raw.0.cast()));Ok(result?)}}

#[cfg(test)]mod tests{
    use super::*;
    #[test]
    fn endpoint_keeps_playing_across_twenty_ms_worker_wakes() {
        let mut pcm = Playout::new().unwrap();
        pcm.queue.resize(60 * 96, 0.25);
        let capacity = 50 * 48;
        let mut padding = 0;
        for _ in 0..12 {
            let frames = pcm.render_frames(capacity, padding);
            pcm.fill(&mut vec![0.0; frames as usize * 2], 1.0);
            padding += frames;
            assert!(padding > 20 * 48, "endpoint would exhaust before next wake");
            padding -= 20 * 48;
            pcm.queue.extend(std::iter::repeat_n(0.25, 20 * 96));
        }
        assert_eq!(pcm.underruns, 0);
    }
    #[test]
    fn empty_decoder_queue_does_not_rebuffer_a_still_playing_endpoint() {
        let mut pcm = Playout::new().unwrap();
        pcm.target_ms = 40;
        pcm.queue.resize(40 * 96, 0.5);
        let frames = pcm.render_frames(2400, 0);
        assert_eq!(frames, 1920);
        pcm.fill(&mut vec![0.0; frames as usize * 2], 1.0);
        assert_eq!(pcm.render_frames(2400, 960), 0);
        assert!(!pcm.buffering);
        assert_eq!(pcm.render_frames(2400, 0), 0);
        assert!(pcm.buffering);
        assert_eq!(pcm.render_frames(2400, 0), 0);
        assert_eq!(pcm.underruns, 1);
    }
    #[test]fn opus_stereo_gain_and_bounded_playout(){
        let mut encoder=opus::Encoder::new(48000,opus::Channels::Stereo,opus::Application::Audio).unwrap();
        let input:Vec<f32>=(0..960).flat_map(|i|{let v=(i as f32*0.1).sin()*0.2;[v,v]}).collect();let mut data=vec![0u8;4000];
        let n=encoder.encode_float(&input,&mut data).unwrap();let mut p=Playout::new().unwrap();
        for i in 0..8{let mut packet=AudioHeader{seq:i,start:i==0,capture_us:u64::from(i)*20000}.encode().to_vec();packet.extend_from_slice(&data[..n]);p.push(&packet);}
        let mut full=vec![0.0;960];p.fill(&mut full,1.0);assert!(full.iter().any(|v|v.abs()>0.001));
        let mut muted=vec![1.0;960];p.fill(&mut muted,0.0);assert!(muted.iter().all(|v|*v==0.0));
        assert!(p.queue.len()<=550*96);p.clear();assert!(!p.has_audio());
    }
    #[test]#[ignore="opens the default playback endpoint, silence only"]fn default_speaker_accepts_native_stereo_silence(){
        unsafe{CoInitializeEx(None,COINIT_MULTITHREADED).ok().unwrap();}
        {let mut speaker=Speaker::open().unwrap();let mut pcm=Playout::new().unwrap();pcm.queue.resize(60*96,0.0);speaker.write(&mut pcm,0.0).unwrap();assert!(speaker.started);}
        unsafe{CoUninitialize();}
    }
}
