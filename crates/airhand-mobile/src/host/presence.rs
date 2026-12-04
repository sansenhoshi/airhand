//! Mobile preview authorization and bounded platform requests. No control session.
use super::*;
use airhand_link::presence::{Keys,registration};
use airhand_proto::presence::{Registration,Preview};
use std::{collections::HashSet,sync::atomic::{AtomicBool,Ordering},time::Instant};
use tokio::sync::oneshot;

#[derive(Default)]
struct Cache {
    registration:Option<(u32,Vec<PublicKey>,Instant,Registration)>,
    seen:HashSet<(PublicKey,u64)>,
    pending:HashMap<u64,oneshot::Sender<Option<Preview>>>,
}

#[cfg(test)]
mod tests {
    use super::*;
    struct Store;
    impl PairingStore for Store {fn changed(&self,_:&PairingState){}}
    fn setup()->(Arc<Presence>,Identity,Identity,Arc<Pairing>,Arc<Queue<String>>) {
        let host=Identity::generate();let controller=Identity::generate();
        let pairing=Arc::new(Pairing::new(Some(PairingState{code:"123456".into(),locked:false,paired:vec![airhand_link::host::Paired{key:hex(controller.public()),name:"test".into(),since:1}]}),Store));
        (Arc::default(),host,controller,pairing,Arc::new(Queue::new(8)))
    }
    fn preview()->Preview {Preview{width:1,height:1,captured_ms:42,png:include_bytes!(concat!(env!("CARGO_MANIFEST_DIR"),"/../airhand-proto/tests/preview.png")).to_vec()}}
    #[tokio::test]
    async fn preview_is_authenticated_bounded_and_replay_safe_without_session(){
        let (presence,host,controller,pairing,events)=setup();
        let reg=presence.registration(&host,&pairing,123456);assert!(!reg.preview);assert_eq!(reg.grants.len(),1);
        presence.set_available(true);let reg=presence.registration(&host,&pairing,123456);assert!(reg.preview);
        assert_eq!(reg,presence.registration(&host,&pairing,123456));
        let keys=Keys::controller(&controller,host.public(),123456).unwrap();let cipher=keys.request(19,&reg.challenge).unwrap();
        let task=tokio::spawn(presence.clone().request(host.clone(),pairing.clone(),events.clone(),123456,19,*controller.public(),cipher.clone()));
        tokio::task::yield_now().await;
        let event:serde_json::Value=serde_json::from_str(&events.pop(Duration::ZERO).unwrap()).unwrap();assert_eq!(event,json!({"type":"previewRequest","request":"19"}));
        presence.complete("19",Some(preview()));
        let encrypted=task.await.unwrap().unwrap();assert_eq!(keys.open_reply(19,&encrypted).unwrap().png,preview().png);
        assert!(presence.clone().request(host,pairing,events.clone(),123456,19,*controller.public(),cipher).await.is_none());
        assert!(events.pop(Duration::ZERO).is_none());
    }
    #[tokio::test]
    async fn revoked_or_locked_preview_never_replies_with_a_platform_image(){
        let (presence,host,controller,pairing,events)=setup();presence.set_available(true);
        let reg=presence.registration(&host,&pairing,123456);let keys=Keys::controller(&controller,host.public(),123456).unwrap();
        let task=tokio::spawn(presence.clone().request(host.clone(),pairing.clone(),events.clone(),123456,20,*controller.public(),keys.request(20,&reg.challenge).unwrap()));
        tokio::task::yield_now().await;assert!(events.pop(Duration::ZERO).is_some());
        pairing.forget();presence.complete("20",Some(preview()));assert!(task.await.unwrap().is_none());
        let reg=presence.registration(&host,&pairing,123456);assert!(reg.grants.is_empty());
        presence.set_available(false);assert!(!presence.registration(&host,&pairing,123456).preview);
    }
    #[tokio::test]
    async fn no_pairing_or_wrong_challenge_cannot_request_pixels(){
        let (presence,host,controller,pairing,events)=setup();presence.set_available(true);
        let reg=presence.registration(&host,&pairing,123456);let keys=Keys::controller(&controller,host.public(),123456).unwrap();
        assert!(presence.clone().request(host.clone(),pairing.clone(),events.clone(),123456,1,*Identity::generate().public(),keys.request(1,&reg.challenge).unwrap()).await.is_none());
        assert!(presence.request(host,pairing,events.clone(),123456,2,*controller.public(),keys.request(2,&[0;16]).unwrap()).await.is_none());
        assert!(events.pop(Duration::ZERO).is_none());
    }
}
#[derive(Default)]
pub(super) struct Presence {available:AtomicBool,cache:Mutex<Cache>}
struct Pending(Arc<Presence>,u64);
impl Drop for Pending {fn drop(&mut self){self.0.cache.lock().unwrap().pending.remove(&self.1);}}
impl Presence {
    pub fn set_available(&self,available:bool){
        if self.available.swap(available,Ordering::AcqRel)!=available {
            let mut cache=self.cache.lock().unwrap();cache.registration=None;cache.pending.clear();cache.seen.clear();
        }
    }
    pub fn registration(&self,identity:&Identity,pairing:&Pairing,code:u32)->Registration {
        let peers:Vec<_>=pairing.state().paired.iter().filter_map(|p|unhex::<32>(&p.key)).collect();
        let available=self.available.load(Ordering::Acquire);
        let mut cache=self.cache.lock().unwrap();
        let fresh=cache.registration.as_ref().is_some_and(|(previous,keys,at,r)|*previous==code&&*keys==peers&&at.elapsed()<Duration::from_secs(300)&&r.preview==available);
        if !fresh {
            let challenge=Identity::generate().public()[..16].try_into().unwrap();
            let reg=registration(identity,code,peers.clone(),challenge,available);
            cache.registration=Some((code,peers,Instant::now(),reg));cache.seen.clear();cache.pending.clear();
        }
        cache.registration.as_ref().unwrap().3.clone()
    }
    pub fn complete(&self,id:&str,preview:Option<Preview>){
        let Ok(id)=id.parse::<u64>()else{return;};
        let preview=preview.filter(|p|airhand_link::presence::validate_preview(p).is_ok());
        if let Some(sender)=self.cache.lock().unwrap().pending.remove(&id){let _=sender.send(preview);}
    }
    pub fn cancel(&self){self.cache.lock().unwrap().pending.clear();}
    pub async fn request(self:Arc<Self>,identity:Identity,pairing:Arc<Pairing>,events:Arc<Queue<String>>,code:u32,id:u64,peer:PublicKey,cipher:Vec<u8>)->Option<Vec<u8>>{
        if !pairing.is_known(&peer)||!self.available.load(Ordering::Acquire){return None;}
        let registration=self.registration(&identity,&pairing,code);
        let keys=Keys::host(&identity,&peer,code).ok()?;
        keys.accept_request(id,&cipher,&registration.challenge).ok()?;
        let (sender,receiver)=oneshot::channel();
        {let mut cache=self.cache.lock().unwrap();
            if cache.pending.len()>=2||cache.seen.len()>=4096||!cache.seen.insert((peer,id)){return None;}
            if !cache.registration.as_ref().is_some_and(|(_,_,_,r)|r.challenge==registration.challenge){return None;}
            cache.pending.insert(id,sender);
        }
        let _pending=Pending(self.clone(),id);
        if !events.push(json!({"type":"previewRequest","request":id.to_string()}).to_string()){return None;}
        let preview=match tokio::time::timeout(Duration::from_secs(6),receiver).await {Ok(Ok(Some(p)))=>p,_=>return None};
        if !pairing.is_known(&peer)||!self.available.load(Ordering::Acquire){return None;}
        if !self.cache.lock().unwrap().registration.as_ref().is_some_and(|(c,_,_,r)|*c==code&&r.challenge==registration.challenge){return None;}
        keys.reply(id,&preview).ok()
    }
}
