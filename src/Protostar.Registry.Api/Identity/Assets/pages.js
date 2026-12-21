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
        said.textContent = "Copy the selected text yourself: the browser did not allow it.";
      }
    });
  }
}

// Passkeys (PasskeyPages). A form marked data-passkey asks the registry for the options, asks the browser for a passkey, puts the answer
// in its credential field and posts itself, so a sign-in ends in a form post and a redirect, as with any other way in. Its button is hidden
// until this script knows passkeys can work here; what goes wrong in the browser is said beside it.
const base64url = {
  bytes: (text) => Uint8Array.from(atob(text.replaceAll("-", "+").replaceAll("_", "/")), (c) => c.charCodeAt(0)),
  text: (buffer) => {
    let binary = "";
    for (const byte of new Uint8Array(buffer)) binary += String.fromCharCode(byte);
    return btoa(binary).replaceAll("+", "-").replaceAll("/", "_").replaceAll("=", "");
  },
};

// The options as the registry sends them (WebAuthn's JSON form), with their binary values made into bytes for the browser.
const creationOptions = (json) => ({
  ...json,
  challenge: base64url.bytes(json.challenge),
  user: { ...json.user, id: base64url.bytes(json.user.id) },
  excludeCredentials: (json.excludeCredentials ?? []).map((c) => ({ ...c, id: base64url.bytes(c.id) })),
});
const requestOptions = (json) => ({
  ...json,
  challenge: base64url.bytes(json.challenge),
  allowCredentials: (json.allowCredentials ?? []).map((c) => ({ ...c, id: base64url.bytes(c.id) })),
});

// The answer in WebAuthn's JSON form, written out rather than with toJSON(), which some password managers' answers lack.
const answer = (credential) => {
  const r = credential.response;
  const response = { clientDataJSON: base64url.text(r.clientDataJSON) };
  if (r.attestationObject) {
    response.attestationObject = base64url.text(r.attestationObject);
    response.transports = r.getTransports?.() ?? [];
  } else {
    response.authenticatorData = base64url.text(r.authenticatorData);
    response.signature = base64url.text(r.signature);
    if (r.userHandle) response.userHandle = base64url.text(r.userHandle);
  }
  return JSON.stringify({
    id: credential.id,
    rawId: base64url.text(credential.rawId),
    type: credential.type,
    authenticatorAttachment: credential.authenticatorAttachment ?? null,
    clientExtensionResults: credential.getClientExtensionResults?.() ?? {},
    response,
  });
};

const said = {
  get: {
    NotAllowedError: "You were not signed in: the passkey prompt was closed or timed out, or this device has no passkey for this registry. Press the button to try again, or sign in another way.",
    InvalidStateError: "This device has no passkey for this registry. Try another device, or sign in another way.",
  },
  // Adding one more to the account page: the browser refuses a device that holds one of the account's passkeys already.
  add: {
    InvalidStateError: "This device already holds one of your passkeys. Choose another device or password manager when your browser asks.",
  },
  create: {
    NotAllowedError: "No passkey was made: the prompt was closed or timed out. Press the button to try again.",
    InvalidStateError: "This device already has a passkey for this registry. Sign in with it, or choose another device or password manager when your browser asks.",
    NotSupportedError: "This device cannot make the kind of passkey this registry needs, one it keeps and unlocks with a fingerprint, face, PIN or screen lock. Choose another device or password manager when your browser asks.",
    ConstraintError: "This device cannot make the kind of passkey this registry needs, one it keeps and unlocks with a fingerprint, face, PIN or screen lock. Choose another device or password manager when your browser asks.",
  },
  SecurityError: "This browser refused to use a passkey at this address.",
  unsupported: "This browser cannot use passkeys. Open this page in another browser, or use another way in.",
  unreachable: "The registry did not answer. Wait a moment, then press the button again.",
};

for (const form of document.querySelectorAll("form[data-passkey]")) {
  const kind = form.dataset.passkey;
  const button = form.querySelector("button");
  const problem = form.querySelector("[data-problem]");
  const say = (text) => { problem.textContent = text; };

  if (!window.PublicKeyCredential || !navigator.credentials) {
    say(said.unsupported);
    continue;
  }
  if (location.origin !== form.dataset.origin) {
    say(`Passkeys for this registry work only at ${form.dataset.origin}. Open the registry there.`);
    continue;
  }
  button.hidden = false;
  // A page the browser kept in its back-forward cache comes back with the button as it was left.
  addEventListener("pageshow", () => { button.disabled = false; });

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    button.disabled = true;
    say("");
    try {
      const options = await fetch(form.dataset.options, { method: "POST", body: new URLSearchParams(new FormData(form)), credentials: "same-origin" });
      if (!options.ok) {
        say(options.headers.get("content-type")?.includes("json") ? (await options.json()).title ?? said.unreachable : said.unreachable);
        button.disabled = false;
        return;
      }
      const json = await options.json();
      const credential = kind === "create"
        ? await navigator.credentials.create({ publicKey: creationOptions(json) })
        : await navigator.credentials.get({ publicKey: requestOptions(json) });
      form.elements.credential.value = answer(credential);
      form.submit();
    } catch (error) {
      // A fetch that could not reach the registry is a TypeError; anything else the browser says is about the prompt.
      const name = error?.name;
      say(("adding" in form.dataset ? said.add[name] : undefined) ?? said[kind][name] ?? (name === "SecurityError" ? said.SecurityError : name === "TypeError" ? said.unreachable : said[kind].NotAllowedError));
      button.disabled = false;
    }
  });
}
