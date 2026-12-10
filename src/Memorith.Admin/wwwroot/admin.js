// Close the narrow-screen menu after an enhanced navigation: Blazor patches the page in place, so the menu's
// checkbox would otherwise stay checked on the next page.
if (window.Blazor) {
    window.Blazor.addEventListener('enhancedload', () => {
        const toggle = document.getElementById('nav-toggle');
        if (toggle) {
            toggle.checked = false;
        }
    });
}
