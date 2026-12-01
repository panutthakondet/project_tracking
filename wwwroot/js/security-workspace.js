(function(){
    'use strict';
    const root=document.querySelector('.security-workspace');if(!root)return;
    root.querySelectorAll('[data-password-toggle]').forEach(button => {
        const input = document.getElementById(button.getAttribute('aria-controls'));
        if (!input) return;

        button.hidden = false;
        button.addEventListener('click', () => {
            const revealed = input.type === 'password';
            input.type = revealed ? 'text' : 'password';
            button.setAttribute('aria-pressed', String(revealed));
        });
    });
    root.querySelectorAll('.security-section-nav a').forEach(link=>link.addEventListener('click',()=>{
        const target=root.querySelector(link.getAttribute('href'));
        if(target&&target.tagName==='DETAILS')target.open=true;
    }));
    root.querySelectorAll('[data-login-form]').forEach(form=>{
        const enabled=form.querySelector('[data-login-enabled]'),type=form.querySelector('[data-login-type]');
        if(!enabled||!type)return;
        const body=form.querySelector('[name="requestData"]');
        const defaults={JsonCookie:'{"membership_no":"{%username%}","password":"{%password%}","des":"","remember":false}',Form:'username={%username%}&password={%password%}',JsonBearer:'{"membership_no":"{%username%}","mem_password":"{%password%}"}'};
        let previous=type.value;
        const sync=()=>{
            form.querySelectorAll('[data-login-kind]').forEach(group=>{group.hidden=group.dataset.loginKind!==type.value;});
            form.querySelectorAll('input:not([type="hidden"]):not([data-login-enabled]),select,textarea').forEach(field=>{
                const group=field.closest('[data-login-kind]');
                field.disabled=!enabled.checked||!!group?.hidden;
                field.required=!field.disabled&&field.hasAttribute('data-login-required')&&field.dataset.loginOptionalPassword!=='true';
            });
            const preset=form.querySelector('[data-login-member-preset]');if(preset)preset.disabled=!enabled.checked;
        };
        enabled.addEventListener('change',sync);
        type.addEventListener('change',()=>{if(body&&body.value===defaults[previous])body.value=defaults[type.value];previous=type.value;sync();});
        form.querySelector('[data-login-member-preset]')?.addEventListener('click',()=>{
            let origin;try{origin=new URL(form.dataset.targetUrl).origin;}catch{return;}
            type.value='JsonBearer';previous='JsonBearer';
            form.querySelector('[name="loginUrl"]').value=origin+'/api/member/auth/login';
            form.querySelector('[name="scanStartUrl"]').value=origin+'/member/';
            form.querySelector('[name="tokenPath"]').value='token';body.value=defaults.JsonBearer;
            sync();
        });
        sync();
    });
    root.querySelectorAll('[data-website-login-form]').forEach(form=>{
        const type=form.querySelector('[data-website-login-type]');
        if(!type)return;
        const body=form.querySelector('[name="requestData"]');
        const admin=form.dataset?.websiteSection==='WebAdmin';
        const legacyDefaults={JsonCookie:'{"membership_no":"{%username%}","password":"{%password%}","des":"","remember":false}',Form:'username={%username%}&password={%password%}',JsonBearer:'{"membership_no":"{%username%}","mem_password":"{%password%}"}'};
        const defaults=admin?{Form:'username={%username%}&password={%password%}&submit=Login',JsonCookie:'{"username":"{%username%}","password":"{%password%}"}',JsonBearer:'{"username":"{%username%}","password":"{%password%}"}'}:legacyDefaults;
        let previous=type.value;
        const sync=()=>form.querySelectorAll('[data-website-login-kind]').forEach(field=>{field.hidden=!field.dataset.websiteLoginKind.split(" ").includes(type.value);});
        type.addEventListener('change',()=>{if(body.value===defaults[previous]||Object.values(legacyDefaults).includes(body.value))body.value=defaults[type.value];previous=type.value;sync();});
        if(admin)form.querySelector('[data-admin-form-preset]')?.addEventListener('click',()=>{
            type.value='Form';previous='Form';body.value=defaults.Form;
            const path=form.querySelector('[name="loginPath"]');if(path&&!path.value.trim())path.value='/adminlogon';
            sync();
        });sync();
    });
    root.querySelectorAll('[data-project-system-kind]').forEach(select => {
        const fields = Array.from(select.form.querySelectorAll('[data-website-system-field]'));
        const sync = () => {
            const website = select.value === 'Website';
            fields.forEach(field => {
                field.hidden = !website;
                field.querySelectorAll('input, select').forEach(input => { input.disabled = !website; });
            });
        };
        select.addEventListener('change', sync);
        sync();
    });
    const storageKey='security-system-open:'+root.dataset.projectId+':'+(root.dataset.workflow||'Formal');
    const systems=Array.from(root.querySelectorAll('[data-system-id]'));
    try{const saved=sessionStorage.getItem(storageKey);systems.forEach(system=>{if(system.dataset.systemId===saved){
        system.open=true;
        const applicationGroup=system.closest('[data-application-group]');
        if(applicationGroup)applicationGroup.open=true;
    }});}catch{}
    systems.forEach(system=>system.addEventListener('toggle',()=>{
        try{if(system.open)sessionStorage.setItem(storageKey,system.dataset.systemId);else if(sessionStorage.getItem(storageKey)===system.dataset.systemId)sessionStorage.removeItem(storageKey);}catch{}
    }));
    const history=root.querySelector('#security-history');if(!history)return;
    if(window.location.hash==='#security-history')history.open=true;
    const rows=Array.from(history.querySelectorAll('[data-history-row]'));
    const search=history.querySelector('[data-history-search]'),status=history.querySelector('[data-history-status]');
    const prev=history.querySelector('[data-history-prev]'),next=history.querySelector('[data-history-next]');
    const count=history.querySelector('[data-history-count]');if(!search||!status||!prev||!next||!count)return;
    const indexed=rows.map(row=>({row,text:row.textContent.toLocaleLowerCase()}));
    let page=0, selectedKind="";const pageSize=10;
    const kindButtons=Array.from(history.querySelectorAll("[data-history-kind]"));
    function render(){
        const query=search.value.trim().toLocaleLowerCase();
        const matches=indexed.filter(item=>(!query||item.text.includes(query))&&(!status.value||item.row.dataset.status===status.value)&&(!selectedKind||item.row.dataset.kind===selectedKind));
        const pages=Math.max(1,Math.ceil(matches.length/pageSize));page=Math.min(page,pages-1);
        rows.forEach(row=>{row.hidden=true;});
        matches.slice(page*pageSize,(page+1)*pageSize).forEach(item=>{item.row.hidden=false;});
        prev.disabled=page===0;next.disabled=page>=pages-1;
        count.textContent=matches.length?'หน้า '+(page+1)+' / '+pages+' · '+matches.length+' รอบ':'ไม่พบรอบสแกนที่ตรงกับการค้นหา';
    }
    kindButtons.forEach(button=>button.addEventListener('click',()=>{
        selectedKind=button.dataset.historyKind;
        kindButtons.forEach(item=>item.setAttribute('aria-pressed',String(item===button)));
        page=0;render();
    }));
    search.addEventListener('input',()=>{page=0;render();});status.addEventListener('change',()=>{page=0;render();});
    prev.addEventListener('click',()=>{if(page>0){page--;render();}});next.addEventListener('click',()=>{if(!next.disabled){page++;render();}});
    history.querySelectorAll('[data-history-controls]').forEach(node=>{node.hidden=false;});render();
}());
