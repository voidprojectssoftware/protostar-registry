// The one script file of the pages the registry shows in a browser (BrowserPage). Every page works without it.

// An invite link is /join#CODE. The code goes in the form and out of the address, so it is not left in the address bar, in the
// tab's history, or in a link someone copies from it.
const code = document.getElementById("code");
if (code) {
  const takeFromAddress = () => {
    if (location.hash.length < 2) return;
    code.value = location.hash.slice(1);
    history.replaceState(null, "", location.pathname + location.search);
  };
  takeFromAddress();
  addEventListener("hashchange", takeFromAddress);
}

// A copy button is only shown where copying works: browsers have no clipboard for a page on plain HTTP.
if (navigator.clipboard) {
  for (const button of document.querySelectorAll("button[data-copies]")) {
    const source = document.getElementById(button.dataset.copies);
    const said = document.getElementById(`${source.id}-copied`);
    button.hidden = false;
    button.addEventListener("click", async () => {
      try {
        await navigator.clipboard.writeText(source.value);
        said.textContent = "Copied.";
      } catch {
        source.select();
        said.textContent = "Copy the selected link yourself: the browser did not allow it.";
      }
    });
  }
}
