var e=s=>s==="have"?"has":s==="be"?"is":s==="do"?"does":/(?:s|sh|ch|x|z|o)$/.test(s)?`${s}es`:/[^aeiou]y$/.test(s)?`${s.slice(0,-1)}ies`:`${s}s`;export{e as a};
