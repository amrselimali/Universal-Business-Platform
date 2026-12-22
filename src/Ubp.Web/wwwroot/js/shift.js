/* طباعة الشفت: طباعة تلقائية بعد الرسم (يمكن الحفظ كـ PDF) */
window.ubpPrintOnLoad = function () {
    setTimeout(function () { window.print(); }, 450);
};

/* فتح صفحة تصدير الشفت في تبويب جديد */
window.ubpOpenPrint = function (url) {
    if (url) window.open(url, '_blank', 'noopener');
};

/* ضبط ديناميكي لعروض أعمدة جداول تقرير الشفت (2026-12-03):
   عرض كل عمود = max(أطول محتوى فعلي في العمود، نص الهيدر) + فراغ مناسب بين الأعمدة،
   وأي فراغ متبقٍ في عرض الجدول يتوزع بالتساوي على كل الأعمدة. ولو المحتوى الكلي
   أعرض من الحاوية، أول عمود ظاهر (عمود الاسم) بياخد عرضه كامل (بحد أقصى 35% من
   الحاوية عشان الأرقام متتكسرش) وباقي الأعمدة بتنكمش بنفس نسبة محتواها، والـ ellipsis
   مع القيمة الكاملة في title بتفضل كملاذ أخير بس للاسم الطويل جداً.
   العروض بتتكتب كنسب مئوية على عناصر <col> (من الـ ColGroup في الـ razor) فالطباعة
   بتاخد نفس نسب الشاشة بالظبط — الطباعة نسخة مطابقة للشاشة في الأبعاد والتكديس.
   بيشتغل بعد كل رسم للكومبوننت (OnAfterRenderAsync) + عند تغيير حجم الحاوية
   (ResizeObserver) + قبل الطباعة مباشرة (beforeprint). من غير JS الجدول بيفضل
   على التخطيط auto من الـ CSS (تدهور سليم). */
(function () {
    var observed = new WeakMap(); // table -> ResizeObserver
    var fitted = new WeakMap(); // table -> بصمة المحتوى والعرض آخر قياس (0347)

    /* قياس max-content لكل عمود (الهيدر + الخلايا معاً) من نسخة مخفية — النسخة لازم
       تتحط جوّا حاوية الجدول الحية (.mud-table-container) عشان تاخد نفس الـ CSS
       المحدد بنطاق الجدول (حجم الخط .8rem، حشو الخلايا، الـ display:block للسطور
       الفرعية)؛ نسخة برّه الحاوية كانت بتقيس بخط 16px وبتضخّم العروض ~55%.
       بترجع bases (أطول محتوى) و floors (الحد الأدنى: للأعمدة الرقمية = المحتوى كامل
       عشان الأرقام مبتتكسرش، ولأعمدة النص = أطول كلمة في الهيدر + الحشو عشان الهيدر
       يلف على سطرين من غير ما يتقص). */
    function measureBases(table) {
        var container = table.closest('.mud-table-container') || document.body;
        var clone = table.cloneNode(true);
        clone.style.cssText = 'position:absolute;top:0;left:0;visibility:hidden;table-layout:auto !important;width:max-content !important;min-width:0 !important;';
        clone.querySelectorAll('colgroup').forEach(function (cg) { cg.remove(); });
        clone.querySelectorAll('th').forEach(function (th) { th.style.width = 'auto'; });
        container.appendChild(clone);
        var ths = clone.querySelectorAll('thead th');
        var bases = Array.prototype.map.call(ths, function (th) { return th.offsetWidth; });
        var floors = Array.prototype.map.call(ths, function (th, ci) {
            var cs = getComputedStyle(th);
            var pad = parseFloat(cs.paddingLeft) + parseFloat(cs.paddingRight);
            var isText = false;
            clone.querySelectorAll('tbody tr').forEach(function (tr) {
                if (tr.children[ci] && tr.children[ci].querySelector('.ubp-ellipsis')) isText = true;
            });
            if (!isText) return bases[ci];
            /* أطول كلمة في الهيدر بقياسها بنفس خط الهيدر. */
            var meas = document.createElement('span');
            meas.style.cssText = 'position:absolute;visibility:hidden;white-space:nowrap;font:' + cs.font + ';letter-spacing:' + cs.letterSpacing + ';';
            document.body.appendChild(meas);
            var max = 0;
            th.textContent.trim().split(/\s+/).forEach(function (w) {
                meas.textContent = w;
                max = Math.max(max, meas.offsetWidth);
            });
            meas.remove();
            return Math.ceil(max + pad);
        });
        clone.remove();
        return { bases: bases, floors: floors };
    }

    /* بصمة رخيصة لمحتوى الجدول وعرض حاويته: كتابة ملاحظة خارج الجداول
       لا تغيّرها فلا يعاد نسخ الجداول وقياسها مع كل حرف، وأي تغيّر فعلي
       في سطر أو قيمة أو عرض يعيد القياس بنفس النتيجة تماماً. */
    function tableSignature(table, container) {
        var text = table.textContent || '';
        var hash = 5381;
        for (var i = 0; i < text.length; i++)
            hash = ((hash << 5) + hash + text.charCodeAt(i)) | 0;
        var inputs = '';
        table.querySelectorAll('input').forEach(function (input) {
            inputs += input.value + '|';
        });
        return container.clientWidth + ':' + text.length + ':' + hash + ':' + inputs;
    }

    function fitTable(table, force) {
        /* العروض بتتحسب من مقاسات الشاشة بس — في وضع الطباعة متتعدّلش (الطباعة
           بتاخد نسب الشاشة زي ما هي؛ إعادة القياس بمقاس خط الطباعة كانت بتغيّر النسب). */
        if (window.matchMedia('print').matches) return;
        var container = table.closest('.mud-table-container');
        if (!container || container.clientWidth === 0) return;
        var signature = tableSignature(table, container);
        if (!force && fitted.get(table) === signature) return;
        var cols = table.querySelectorAll('colgroup col');
        var ths = table.querySelectorAll('thead th');
        if (!cols.length || cols.length !== ths.length) return;
        var measured = measureBases(table);
        var bases = measured.bases, floors = measured.floors;
        var n = ths.length;
        /* عمود Audit الأول (col.ubp-audit-col) ثابت 24px: محجوز من العرض المتاح
           ومستبعد من التوزيع المئوي، عشان المربع يفضل كامل جوّه حدود الجدول
           ومفيش عمود تاني يزاحمه أو يقصّه. */
        var AUDIT_W = 24;
        var fixed = {};
        for (var f = 0; f < n; f++) {
            if (cols[f].classList && cols[f].classList.contains('ubp-audit-col')) fixed[f] = AUDIT_W;
        }
        /* الأعمدة المخفية بالـ responsive (زي «متسبب الشكوى» تحت 960px) بتفضل من غير
           عرض مضبوط — في الطباعة بتظهر وبتاخد الباقي تلقائياً، وعلى الشاشة مخفية أصلاً. */
        var visible = [];
        for (var i = 0; i < n; i++) {
            if (!(i in fixed) && getComputedStyle(ths[i]).display !== 'none') visible.push(i);
        }
        if (!visible.length) return;
        var avail = container.clientWidth;
        Object.keys(fixed).forEach(function (k) { avail -= fixed[k]; });
        if (avail <= 0) return;
        var total = 0;
        visible.forEach(function (i) { total += bases[i]; });
        var widths = {};
        if (total <= avail) {
            /* فراغ زيادة: يتوزع بالتساوي على كل الأعمدة الظاهرة. */
            var extra = (avail - total) / visible.length;
            visible.forEach(function (i) { widths[i] = bases[i] + extra; });
        } else {
            /* عجز: أول عمود ظاهر (الاسم) بياخد عرضه كامل لحد 35% من الحاوية، وباقي
               الأعمدة بتاخد حدّها الأدنى (الهيدر كامل/الأرقام كاملة) + الباقي بيتوزع
               بنفس نسبة (المحتوى − الحد الأدنى) — فمفيش هيدر يتقص ومفيش رقم يتقطع،
               والنص الطويل بس هو اللي بيتقص بـ ellipsis كملاذ أخير. */
            var first = visible[0];
            var firstW = Math.min(bases[first], avail * 0.35);
            var rest = avail - firstW;
            var floorSum = 0, slackSum = 0;
            visible.forEach(function (i) {
                if (i !== first) { floorSum += floors[i]; slackSum += Math.max(0, bases[i] - floors[i]); }
            });
            widths[first] = firstW;
            if (floorSum <= rest && slackSum > 0) {
                var extraPerSlack = (rest - floorSum) / slackSum;
                visible.forEach(function (i) {
                    if (i !== first) widths[i] = floors[i] + Math.max(0, bases[i] - floors[i]) * extraPerSlack;
                });
            } else if (floorSum > 0) {
                /* حتى الحدود الدنيا مش متسعة (شاشة ضيقة جداً) — تناسب على قدها. */
                visible.forEach(function (i) {
                    if (i !== first) widths[i] = floors[i] * rest / floorSum;
                });
            } else {
                visible.forEach(function (i) { if (i !== first) widths[i] = 0; });
            }
        }
        var sum = 0;
        visible.forEach(function (i) { sum += widths[i]; });
        if (sum <= 0) return;
        for (var j = 0; j < n; j++) {
            if (j in fixed) {
                cols[j].style.width = fixed[j] + 'px';
            } else if (visible.indexOf(j) >= 0) {
                /* النسبة من العرض المتاح بعد حجز عمود Audit الثابت، فمجموع
                   النسب + الـ24px = عرض الحاوية بالظبط. */
                cols[j].style.width = (widths[j] / (sum + AUDIT_W * Object.keys(fixed).length) * 100).toFixed(2) + '%';
            } else {
                cols[j].style.width = '';
            }
        }
        /* inline !important عشان يهزم table-layout:auto !important من الـ CSS
           (التخطيط الثابت هو اللي بيخلي عروض الـ <col> هي الحاكمة). */
        table.style.setProperty('table-layout', 'fixed', 'important');
        /* علَم للطباعة: لما الأعمدة متظبطة، قاعدة الطباعة بتلغي العروض النسبية
           المكتوبة inline على الـ th (كروم بيخلطها مع عروض الـ <col> في الـ fixed
           layout فالنسب مبتطابقش الشاشة) — ومن غير العلَم ده الـ th بتفضل هي البديل. */
        table.classList.add('ubp-cols-fitted');
        fitted.set(table, signature);
    }

    window.ubpFitShiftReportTables = function () {
        var tables = document.querySelectorAll('.ubp-shift-report table.mud-table-root');
        tables.forEach(function (table) {
            fitTable(table);
            if (!observed.has(table)) {
                var container = table.closest('.mud-table-container');
                if (container && 'ResizeObserver' in window) {
                    var ro = new ResizeObserver(function () {
                        requestAnimationFrame(function () { fitTable(table); });
                    });
                    ro.observe(container);
                    observed.set(table, ro);
                }
            }
        });
    };

    /* إعادة الضبط قبل الطباعة مباشرة (النسب محسوبة من الشاشة فالطباعة بتطابقها). */
    if (!window.__ubpShiftPrintHook) {
        window.__ubpShiftPrintHook = true;
        window.addEventListener('beforeprint', function () {
            try { document.querySelectorAll('.ubp-shift-report table.mud-table-root').forEach(function (t) { fitTable(t, true); }); } catch (e) { /* تجاهل */ }
        });
    }
})();
