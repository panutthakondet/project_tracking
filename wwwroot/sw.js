// Cache only public PWA resources. Authenticated pages, API responses and uploads stay network-only.
const CACHE='projecttracking-pwa-v6';
const publicFiles=['offline.html','pwa/icon-192-v4.png','pwa/icon-512-v4.png','pwa/icon-maskable-512-v4.png','pwa/apple-touch-icon-v4.png'];
const scoped=path=>new URL(path,self.registration.scope).href;
self.addEventListener('install',event=>{
    event.waitUntil(caches.open(CACHE).then(cache=>cache.addAll(publicFiles.map(scoped))));
    // Do not skipWaiting: an update must not reload an unsaved note or form.
});
self.addEventListener('activate',event=>{
    event.waitUntil((async()=>{
        const keys=await caches.keys();
        await Promise.all(keys.filter(key=>key.startsWith('projecttracking-pwa-')&&key!==CACHE).map(key=>caches.delete(key)));
        await self.clients.claim();
    })());
});
self.addEventListener('fetch',event=>{
    const request=event.request,url=new URL(request.url);
    if(request.method!=='GET'||url.origin!==self.location.origin)return;
    // Let the browser own authentication redirects, cookies and session transitions.
    const scopePath=new URL(self.registration.scope).pathname.replace(/\/$/,'');
    const appPath=url.pathname.slice(scopePath.length);
    if(/^\/Auth(?:\/|$)/i.test(appPath))return;
    if(request.mode==='navigate'){
        event.respondWith(fetch(request,{cache:'no-store'}).catch(async()=>{
            const cache=await caches.open(CACHE);
            return await cache.match(scoped('offline.html'))||Response.error();
        }));
        return;
    }
    if(publicFiles.some(path=>scoped(path)===url.href)){
        event.respondWith(caches.open(CACHE).then(async cache=>await cache.match(request)||fetch(request)));
    }
});

self.addEventListener('push',event=>{
    let data={};try{data=event.data?.json()||{};}catch{}
    const base=new URL(self.registration.scope);let target=base.href;
    try{const url=new URL(data.url,base);if(url.origin===base.origin&&url.pathname.startsWith(base.pathname+'WorkNotifications/Open/'))target=url.href;}catch{}
    event.waitUntil((async()=>{
        const title=typeof data.title==='string'&&data.title.trim()?data.title:'ProjectTracking';
        const body=typeof data.body==='string'&&data.body.trim()?data.body:'คุณมีแจ้งเตือนงานใหม่ เปิดแอปเพื่อดูรายละเอียด';
        await self.registration.showNotification(title,{
            body,
            icon:new URL('pwa/icon-192-v4.png',base).href,
            tag:typeof data.tag==='string'?data.tag.slice(0,100):'projecttracking-work',data:{url:target}
        });
        for(const client of await self.clients.matchAll({type:'window',includeUncontrolled:true}))client.postMessage({type:'notification:new'});
    })());
});
self.addEventListener('notificationclick',event=>{
    event.notification.close();
    event.waitUntil((async()=>{
        const base=new URL(self.registration.scope);let target=base.href;
        try{const url=new URL(event.notification.data?.url,base);if(url.origin===base.origin&&url.pathname.startsWith(base.pathname))target=url.href;}catch{}
        const windows=await self.clients.matchAll({type:'window',includeUncontrolled:true});
        const existing=windows.find(client=>client.url===target);
        if(existing)await existing.focus();else await self.clients.openWindow(target);
    })());
});
