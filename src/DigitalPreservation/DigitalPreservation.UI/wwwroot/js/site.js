
const permittedSlugString = "abcdefghijklmnopqrstuvwxyz0123456789.-_";
const permittedSlugChars = permittedSlugString.split('');

// Keeps --dlip-header-height (site.css) equal to the sticky header's real height, so
// scroll-padding-top never leaves a keyboard-focused control behind it (WCAG 2.4.11). The
// header isn't a fixed height: it grows when it wraps below Bootstrap's md breakpoint - a
// narrow window, or a desktop browser zoomed in - or when a long signed-in name wraps in the
// brand column (review on #384). Runs on every page, since the header is in the shared layout.
const stickyHeader = document.querySelector('header.sticky-top');
if (stickyHeader) {
    new ResizeObserver(() => document.documentElement.style.setProperty(
        '--dlip-header-height', stickyHeader.offsetHeight + 'px')).observe(stickyHeader);
}

// A dialogue for typing something in starts with its first field focused: the field marked
// data-autofocus. Not the HTML autofocus attribute, which browsers act on at page load, while the
// dialogue is still hidden. On shown, not show: as the fade-in ends, Bootstrap moves focus to the
// dialogue itself, just before shown. Bootstrap's modal events bubble, so this covers dialogues
// built later by script too. Confirmations are deliberately left unmarked, so Enter can't confirm
// something destructive.
//
// A field can be clicked, and typed into, during the fade-in. That field gets focus back instead:
// otherwise the rest of the typing goes into the data-autofocus field (digital-preservation#502).
const focusedDuringFadeIn = new WeakMap();
document.addEventListener('show.bs.modal', event => {
    const dialogue = event.target;
    focusedDuringFadeIn.delete(dialogue);
    const remember = focusEvent => {
        if (focusEvent.target !== dialogue) {
            focusedDuringFadeIn.set(dialogue, focusEvent.target);
        }
    };
    dialogue.addEventListener('focusin', remember);
    dialogue.addEventListener('shown.bs.modal', () => dialogue.removeEventListener('focusin', remember), { once: true });
    dialogue.addEventListener('hidden.bs.modal', () => dialogue.removeEventListener('focusin', remember), { once: true });
});
document.addEventListener('shown.bs.modal', event => {
    const dialogue = event.target;
    const earlier = focusedDuringFadeIn.get(dialogue);
    focusedDuringFadeIn.delete(dialogue);
    const field = earlier && dialogue.contains(earlier) ? earlier : dialogue.querySelector('[data-autofocus]');
    field?.focus();
});

document.querySelectorAll('form.single-submit').forEach(form => {
    form.addEventListener('submit', function(event) {
        if (this.dataset.submitted && this.dataset.submitted === "submitted") {
            event.preventDefault();
            return;
        }
        this.dataset.submitted = "submitted";
        
        // we don't want to disable the buttons, because that would prevent any value=x they have being submitted
        // But we can visually indicate it is disabled with CSS (and aria-disabled)
        this.querySelectorAll('button, input[type="submit"]').forEach(button => {
            button.classList.add("disabled");
            button.setAttribute('aria-disabled', 'true');
        });
        // Not all submit buttons are descendants of their forms
        if(event.submitter){
            event.submitter.classList.add("disabled");
            event.submitter.setAttribute('aria-disabled', 'true');
        }
    });
});
