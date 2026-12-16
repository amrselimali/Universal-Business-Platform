/* طباعة الإيصال الحراري 80mm: نسخ الإيصال إلى جذر طباعة مستقل آخر الـ body
   حتى يُخفى باقي الصفحة بـ display:none في الطباعة ولا يترقّم طولها
   (الإخفاء بـ visibility كان يطلع الإيصال الواحد 6 صفحات — 2026-12-16).
   قاعدة @page تُحقن وقت طباعة الإيصال فقط وتُزال بعدها، فلا تمس
   طباعة التقارير. القواعد الثابتة في css/thermal-print.css. */
window.ubpPrint = function () {
    const receipt = document.querySelector('.ubp-print-receipt');
    if (!receipt) { window.print(); return; }

    // تنظيف أي بقايا من طباعة سابقة لم يصلها حدث afterprint.
    document.querySelectorAll('.ubp-receipt-print-root, #ubp-thermal-page')
        .forEach(function (el) { el.remove(); });

    const root = document.createElement('div');
    root.className = 'ubp-receipt-print-root';
    const clone = receipt.cloneNode(true);
    // بلا معرفات مكررة في النسخة المطبوعة.
    clone.removeAttribute('id');
    clone.querySelectorAll('[id]').forEach(function (el) { el.removeAttribute('id'); });
    root.appendChild(clone);
    document.body.appendChild(root);

    // مقاس صفحة الرول بهوامش صفر لهذه الطباعة وحدها.
    const pageStyle = document.createElement('style');
    pageStyle.id = 'ubp-thermal-page';
    pageStyle.textContent = '@page { size: 80mm auto; margin: 0; }';
    document.head.appendChild(pageStyle);

    document.body.classList.add('ubp-pos-print');
    window.addEventListener('afterprint', function handler() {
        document.body.classList.remove('ubp-pos-print');
        root.remove();
        pageStyle.remove();
        window.removeEventListener('afterprint', handler);
    });
    window.print();
};
