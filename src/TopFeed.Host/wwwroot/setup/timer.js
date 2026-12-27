// Time left on the first-start setup page (Security/AccountEndpoints.cs). Under /setup/, which is open during the setup.
(function () {
    var el = document.getElementById("timer"), out = document.getElementById("left");
    var end = Date.now() + parseInt(el.dataset.seconds, 10) * 1000;
    function tick() {
        var s = Math.max(0, Math.round((end - Date.now()) / 1000));
        out.textContent = Math.floor(s / 60) + ":" + ("0" + (s % 60)).slice(-2);
        if (s <= 0) { location.reload(); return; }
        setTimeout(tick, 500);
    }
    tick();
})();
