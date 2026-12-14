export async function generatePdfAsBase64(elementId) {
    const element = document.getElementById(elementId);
    if (!element) {
        console.error(`找不到指定的 PDF 元素: #${elementId}`);
        return null;
    }

    // 確保元素內所有圖片（含 Base64 簽名與 QR Code）皆已載入解碼完成
    const images = Array.from(element.querySelectorAll('img'));
    await Promise.all(
        images.map(img => {
            if (img.complete && img.naturalHeight !== 0) return Promise.resolve();
            return new Promise(resolve => {
                img.onload = resolve;
                img.onerror = resolve;
            });
        })
    );

    const captureWidth = 720;
    const contentWidth = 704;
    const prevScrollX = window.scrollX || document.documentElement.scrollLeft || 0;
    const prevScrollY = window.scrollY || document.documentElement.scrollTop || 0;

    // 強制鎖定 html2pdf 內部容器樣式，避免 Android WebAPK / PWA 將容器壓縮或置中偏移
    const applyContainerLock = (doc) => {
        doc.querySelectorAll('.html2pdf__overlay').forEach(el => {
            el.style.setProperty('position', 'fixed', 'important');
            el.style.setProperty('left', '0px', 'important');
            el.style.setProperty('top', '0px', 'important');
            el.style.setProperty('right', 'auto', 'important');
            el.style.setProperty('width', `${captureWidth}px`, 'important');
            el.style.setProperty('min-width', `${captureWidth}px`, 'important');
            el.style.setProperty('max-width', 'none', 'important');
            el.style.setProperty('margin', '0', 'important');
            el.style.setProperty('padding', '0', 'important');
            el.style.setProperty('overflow', 'visible', 'important');
            el.style.setProperty('transform', 'none', 'important');
        });

        doc.querySelectorAll('.html2pdf__container').forEach(el => {
            el.style.setProperty('position', 'absolute', 'important');
            el.style.setProperty('left', '0px', 'important');
            el.style.setProperty('top', '0px', 'important');
            el.style.setProperty('right', 'auto', 'important');
            el.style.setProperty('width', `${captureWidth}px`, 'important');
            el.style.setProperty('min-width', `${captureWidth}px`, 'important');
            el.style.setProperty('max-width', `${captureWidth}px`, 'important');
            el.style.setProperty('margin', '0', 'important');
            el.style.setProperty('padding', '0', 'important');
            el.style.setProperty('background', '#ffffff', 'important');
            el.style.setProperty('transform', 'none', 'important');
            el.style.setProperty('box-sizing', 'border-box', 'important');
        });
    };

    const fixStyle = document.createElement('style');
    fixStyle.id = 'html2pdf-pwa-fix-style';
    fixStyle.textContent = `
        .html2pdf__overlay, .html2pdf__container {
            left: 0 !important;
            top: 0 !important;
            right: auto !important;
            margin: 0 !important;
            padding: 0 !important;
            width: ${captureWidth}px !important;
            min-width: ${captureWidth}px !important;
            max-width: none !important;
            transform: none !important;
            box-sizing: border-box !important;
        }
    `;
    document.head.appendChild(fixStyle);

    // 匯出前歸零捲動位置，避免 Android PWA 產生視窗捲動偏移
    window.scrollTo(0, 0);

    const opt = {
        margin: [10, 8, 10, 8],
        filename: 'completion-report.pdf',
        image: { type: 'jpeg', quality: 0.98 },
        html2canvas: {
            scale: 2,
            useCORS: true,
            logging: false,
            x: 0,
            y: 0,
            scrollX: 0,
            scrollY: 0,
            width: captureWidth,
            windowWidth: captureWidth,
            backgroundColor: '#ffffff',
            onclone: (clonedDoc) => {
                // 鎖定複製後的根節點寬度，避免 PWA 412px 視窗寬度截斷畫布
                clonedDoc.documentElement.style.setProperty('width', `${captureWidth}px`, 'important');
                clonedDoc.documentElement.style.setProperty('min-width', `${captureWidth}px`, 'important');
                clonedDoc.documentElement.style.setProperty('margin', '0', 'important');
                clonedDoc.documentElement.style.setProperty('padding', '0', 'important');
                clonedDoc.documentElement.style.setProperty('overflow', 'visible', 'important');

                clonedDoc.body.style.setProperty('width', `${captureWidth}px`, 'important');
                clonedDoc.body.style.setProperty('min-width', `${captureWidth}px`, 'important');
                clonedDoc.body.style.setProperty('margin', '0', 'important');
                clonedDoc.body.style.setProperty('padding', '0', 'important');
                clonedDoc.body.style.setProperty('overflow', 'visible', 'important');

                applyContainerLock(clonedDoc);

                clonedDoc.querySelectorAll(`#${elementId}`).forEach(target => {
                    target.style.setProperty('width', `${contentWidth}px`, 'important');
                    target.style.setProperty('min-width', `${contentWidth}px`, 'important');
                    target.style.setProperty('max-width', `${contentWidth}px`, 'important');
                    target.style.setProperty('margin', '0 8px', 'important');
                    target.style.setProperty('padding', '0', 'important');
                    target.style.setProperty('box-sizing', 'border-box', 'important');
                    target.style.setProperty('-webkit-text-size-adjust', '100%', 'important');
                    target.style.setProperty('text-size-adjust', '100%', 'important');
                });
            }
        },
        jsPDF: {
            unit: 'mm',
            format: 'a4',
            orientation: 'portrait'
        },
        pagebreak: {
            mode: ['css', 'legacy'],
            avoid: ['.pdf-avoid-break', '.pdf-section', 'tr']
        }
    };

    try {
        const pdfBase64 = await html2pdf()
            .set(opt)
            .from(element)
            .toContainer()
            .then(() => {
                // 在 html2canvas 開始量測座標前，直接覆寫活體 DOM 的行內樣式
                applyContainerLock(document);
            })
            .toCanvas()
            .toPdf()
            .outputPdf('datauristring');

        return pdfBase64;
    } catch (error) {
        console.error('產生 PDF 失敗:', error);
        throw error;
    } finally {
        if (fixStyle.parentNode) {
            fixStyle.parentNode.removeChild(fixStyle);
        }
        window.scrollTo(prevScrollX, prevScrollY);
    }
}