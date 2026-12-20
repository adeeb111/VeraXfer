var o=new WeakSet;function r(e){return o.add(e),e}var l=e=>o.has(e);function s(e,n){let t=e.filter(n);return l(e)?r(t):t}export{r as a,l as b,s as c};
