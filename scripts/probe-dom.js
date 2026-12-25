// DOM probe: wrapper identity, id index, document.all, fragments, deferred style
var out = [];

// 1. wrapper identity: same element → same object, every path
var byId = document.getElementById("a2");
var byAll = document.all["a2"];
var byAllCall = document.all("a2");
var byName = document.getElementsByName("n1")[0];
out.push(byId === byAll ? "identity:byId==all[key]" : "identity:byId!=all[key]");
out.push(byId === byAllCall ? "identity:byId==all(key)" : "identity:byId!=all(k)");
out.push(byId === byName ? "identity:byId==byName" : "identity:byId!=byName");
var byId2 = document.getElementById("a2");
out.push(byId === byId2 ? "identity:stable" : "identity:unstable");
out.push(byId.parentNode.tagName === "BODY" ? "identity:parentNode" : "identity:parentNode-mismatch");
out.push(byId.style === byId.style ? "identity:style" : "identity:style-unstable");

// 2. getElementById after DOM mutations (index invalidation)
var fresh = document.createElement("div");
fresh.id = "late";
document.body.appendChild(fresh);
out.push(document.getElementById("late") === fresh ? "index:late-insert" : "index:late-insert-FAIL");
fresh.id = "renamed";
out.push(document.getElementById("renamed") === fresh ? "index:rename" : "index:rename-FAIL");
out.push(document.getElementById("late") === null ? "index:old-gone" : "index:old-gone-FAIL");
document.body.removeChild(fresh);
out.push(document.getElementById("renamed") === null ? "index:removed" : "index:removed-FAIL");

// case-insensitive fallback
out.push(document.getElementById("A1") === document.getElementById("a1") ? "index:ci" : "index:ci-FAIL");

// 3. document.all named lookups (name attribute through the index)
out.push(document.all["namedlink"].tagName + ":" + document.all["namedlink"].href.length);
out.push(document.all["namedlink"] === document.links[2] || String(document.all["namedlink"].tagName));

// 4. createDocumentFragment: batch build then splice
var frag = document.createDocumentFragment();
out.push(frag.nodeType === 11 ? "frag:nodeType" : "frag:nodeType-FAIL");
for (var i = 0; i < 5; i++) {
  var d = document.createElement("span");
  d.id = "fs" + i;
  d.appendChild(document.createTextNode("t" + i));
  frag.appendChild(d);
}
out.push(frag.childNodes.length === 5 ? "frag:childNodes" : "frag:childNodes-FAIL:" + frag.childNodes.length);
out.push(frag.firstChild.id === "fs0" ? "frag:firstChild" : "frag:firstChild-FAIL");
var p1 = document.getElementById("p1");
p1.appendChild(frag);
out.push(p1.childNodes.length >= 5 ? "frag:spliced" : "frag:spliced-FAIL:" + p1.childNodes.length);
out.push(document.getElementById("fs3") !== null ? "frag:indexed-after-splice" : "frag:indexed-FAIL");

// 5. style: reads/writes round-trip, cssText, className
byId.style.color = "red";
byId.style.backgroundColor = "blue";
out.push(byId.style.color === "red" ? "style:read-back" : "style:read-back-FAIL");
out.push(byId.style.backgroundColor === "blue" ? "style:read-back2" : "style:read-back2-FAIL");
byId.style.color = "";
out.push(byId.style.color === "" ? "style:remove" : "style:remove-FAIL");
byId.className = "c1";
out.push(byId.className === "c1" ? "style:className" : "style:className-FAIL");

// 6. document.title write path (dom benchmark shape)
document.title = "tick" + 5;
out.push(document.title === "tick5" ? "title:write" : "title:FAIL");

// 7. images/links collections still behave (wrapper identity through them)
out.push(document.images[0] === document.images[0] ? "coll:stable" : "coll:unstable");
out.push(document.images.length === 19 ? "coll:len" : "coll:len-FAIL:" + document.images.length);

var s = 0;
for (var k = 0; k < 100; k++) {
  for (var j = 0; j < document.images.length; j++) {
    var w = document.images[j].width;
    document.images[j].width = w;
    s += document.images[j].width;
  }
}
out.push("loop:" + s);

print(out.join("\n"));
