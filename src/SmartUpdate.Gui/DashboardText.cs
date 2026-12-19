using System.Globalization;
using System.Windows;

namespace SmartUpdate.Gui;

internal static class DashboardText
{
    public static string DefaultLanguage => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName switch
    {
        "ar" => "ar", "fr" => "fr", _ => "en"
    };

    public static string Get(string key, string language)
    {
        var entry = Strings[key];
        return language switch { "ar" => entry.Arabic, "fr" => entry.French, _ => entry.English };
    }

    public static void Apply(ResourceDictionary resources, string language)
    {
        foreach (var key in Strings.Keys)
            resources[key] = Get(key, language);
    }

    private static readonly Dictionary<string, (string English, string Arabic, string French)> Strings = new()
    {
        ["Maintenance"] = ("Maintenance", "الصيانة", "Maintenance"),
        ["MaintenanceHint"] = ("Local scan, repairs, downloads and history (English)", "الفحص المحلي والإصلاح والتنزيلات والسجل (بالإنجليزية)", "Analyse locale, réparations, téléchargements et historique (en anglais)"),
        ["ScanPage"] = ("Scan", "الفحص", "Analyse"),
        ["Drivers"] = ("Drivers", "التعريفات", "Pilotes"),
        ["Apps"] = ("Applications", "التطبيقات", "Applications"),
        ["Tools"] = ("Offline tools", "أدوات بلا إنترنت", "Outils hors ligne"),
        ["Log"] = ("Activity", "سجل النشاط", "Historique"),
        ["SystemTitle"] = ("This PC", "هذا الحاسوب", "Cet ordinateur"),
        ["MinimizeText"] = ("Minimize", "تصغير", "Réduire"),
        ["MaximizeText"] = ("Maximize or restore", "تكبير أو استعادة", "Agrandir ou restaurer"),
        ["CloseText"] = ("Close", "إغلاق", "Fermer"),
        ["Ready"] = ("Check your drivers", "افحص تعريفات جهازك", "Vérifiez vos pilotes"),
        ["Intro"] = ("Find missing drivers, device issues and available updates.", "اكتشف التعريفات المفقودة ومشكلات الأجهزة والتحديثات المتاحة.", "Détectez les pilotes manquants, les anomalies et les mises à jour."),
        ["Scan"] = ("SCAN", "فحص", "ANALYSER"),
        ["Start"] = ("Scan now", "افحص الآن", "Analyser"),
        ["Scanning"] = ("Scanning your PC", "جارٍ فحص جهازك", "Analyse en cours"),
        ["Working"] = ("Checking hardware and looking for drivers on Windows Update…", "جارٍ قراءة مكوّنات الجهاز والبحث عن التعريفات عبر Windows Update…", "Inventaire du matériel et recherche de pilotes sur Windows Update…"),
        ["Stop"] = ("Cancel", "إلغاء", "Annuler"),
        ["Cancelled"] = ("Scan cancelled", "أُلغي الفحص", "Analyse annulée"),
        ["Failed"] = ("Scan failed. See Activity for details.", "تعذّر الفحص. راجع سجل النشاط للتفاصيل.", "Échec de l’analyse. Consultez l’historique."),
        ["Safe"] = ("Scanning won’t install drivers or restart your PC.", "لن يثبّت الفحص أي تعريف ولن يعيد تشغيل الجهاز.", "L’analyse n’installe aucun pilote et ne redémarre pas le PC."),
        ["Checked"] = ("Devices checked", "الأجهزة المفحوصة", "Périphériques vérifiés"),
        ["Problems"] = ("Device issues", "مشكلات الأجهزة", "Anomalies"),
        ["Offers"] = ("Driver offers", "تعريفات مقترحة", "Pilotes proposés"),
        ["Never"] = ("No scans yet", "لم يُجرَ أي فحص بعد", "Aucune analyse effectuée"),
        ["Last"] = ("Last scan", "آخر فحص", "Dernière analyse"),
        ["Complete"] = ("Scan complete", "اكتمل الفحص", "Analyse terminée"),
        ["ReviewResults"] = ("Open a result below to review the matching devices.", "اختر إحدى النتائج أدناه لمراجعة الأجهزة المطابقة.", "Sélectionnez un résultat ci-dessous pour voir les périphériques."),
        ["Again"] = ("RESCAN", "إعادة الفحص", "RÉANALYSER"),
        ["Before"] = ("Run a scan to see the results for this PC.", "ابدأ الفحص لعرض نتائج هذا الحاسوب.", "Lancez une analyse pour voir les résultats de cet ordinateur."),
        ["All"] = ("All devices", "الكل", "Tous"),
        ["Issues"] = ("Issues", "المشكلات", "Anomalies"),
        ["Available"] = ("Offers", "المقترحات", "Propositions"),
        ["SearchDevices"] = ("Search device or hardware ID", "اسم الجهاز أو معرّف العتاد", "Nom ou identifiant matériel"),
        ["None"] = ("No matching results.", "لا توجد نتائج مطابقة.", "Aucun résultat correspondant."),
        ["Missing"] = ("Missing driver", "تعريف مفقود", "Pilote manquant"),
        ["Problem"] = ("Device issue", "مشكلة في الجهاز", "Anomalie détectée"),
        ["Newer"] = ("Newer driver found", "يتوفر تعريف أحدث", "Pilote plus récent"),
        ["OfficialOffer"] = ("Offered by Windows Update", "اقتراح من Windows Update", "Proposé par Windows Update"),
        ["NoOffer"] = ("No matching offer", "لا يوجد اقتراح مطابق", "Aucune offre correspondante"),
        ["Unavailable"] = ("Source unavailable", "المصدر غير متاح", "Source indisponible"),
        ["Uncertain"] = ("Needs review", "يحتاج إلى مراجعة", "À vérifier"),
        ["Incomplete"] = ("Windows Update was unavailable. Local findings are still shown.", "خدمة Windows Update غير متاحة. تظهر نتائج الفحص المحلي فقط.", "Windows Update est indisponible. Les résultats locaux restent visibles."),
        ["Exact"] = ("An exact hardware match is available. A newer version is not confirmed.", "التعريف يطابق معرّف العتاد، لكن لم يتأكد أنه أحدث من المثبّت.", "L’identifiant correspond. La version la plus récente reste à confirmer."),
        ["NewerHelp"] = ("The provider and hardware ID match and the version is newer.", "يتطابق المزوّد ومعرّف العتاد ورقم الإصدار أحدث.", "Même fournisseur et identifiant matériel, version plus récente."),
        ["NoOfferHelp"] = ("No matching upgrade was offered by the sources checked.", "لم تعرض المصادر المفحوصة ترقية مطابقة.", "Aucune mise à niveau correspondante dans les sources consultées."),
        ["UncertainHelp"] = ("There is not enough information to verify an upgrade.", "لا تكفي البيانات المتاحة لتأكيد الترقية.", "Informations insuffisantes pour confirmer une mise à niveau."),
        ["Code10"] = ("Windows could not start this device.", "تعذّر على ويندوز تشغيل هذا الجهاز.", "Windows ne peut pas démarrer ce périphérique."),
        ["Code14"] = ("Restart required.", "يلزم إعادة تشغيل الحاسوب.", "Redémarrage requis."),
        ["Code22"] = ("This device is disabled.", "هذا الجهاز معطّل في ويندوز.", "Périphérique désactivé."),
        ["Code28"] = ("Windows reports that no driver is installed.", "يُفيد ويندوز بأن التعريف غير مثبّت.", "Windows indique qu’aucun pilote n’est installé."),
        ["Code43"] = ("Windows stopped this device after an error.", "أوقف ويندوز هذا الجهاز بعد حدوث خطأ.", "Windows a arrêté le périphérique suite à une erreur."),
        ["Code45"] = ("Device disconnected.", "الجهاز غير متصل.", "Périphérique déconnecté."),
        ["ProblemHelp"] = ("Check this error in Device Manager.", "راجع هذا الخطأ في إدارة الأجهزة.", "Consultez le Gestionnaire de périphériques."),
        ["Installed"] = ("Installed driver", "التعريف المثبّت", "Pilote installé"),
        ["HardwareId"] = ("Hardware ID", "معرّف العتاد", "Identifiant matériel"),
        ["Review"] = ("Open optional updates", "فتح التحديثات الاختيارية", "Mises à jour facultatives"),
        ["OtherOffers"] = ("Additional Windows offers for review", "اقتراحات أخرى من ويندوز للمراجعة", "Autres offres Windows à vérifier"),
        ["OtherHelp"] = ("These offers are not assigned to a specific device in the list. Check them in Windows Update.", "لم تُربط هذه الاقتراحات بقطعة محددة في القائمة. راجعها في Windows Update.", "Ces offres ne sont pas associées à un périphérique de la liste. Consultez Windows Update."),
        ["Wizard"] = ("Update driver…", "تحديث التعريف…", "Mettre à jour le pilote…"),
        ["WizardAsk"] = ("Open the Windows driver wizard for this device? Choose the driver in Windows. You can also browse a local folder. This action may change the driver. Automatic rollback is unavailable.", "هل تريد فتح معالج ويندوز لتحديث تعريف هذه القطعة؟ يمكنك اختيار التعريف من ويندوز أو من مجلد محلي. قد تؤدي المتابعة إلى تغيير التعريف، ولا يتوفر تراجع تلقائي.", "Ouvrir l’assistant Windows pour ce périphérique ? Choisissez le pilote dans Windows ou dans un dossier local. Le pilote peut changer. La restauration automatique est indisponible."),
        ["WizardDenied"] = ("The Windows wizard needs administrator rights. You can also use Optional updates below.", "يحتاج معالج ويندوز إلى صلاحيات المسؤول. يمكنك أيضًا استخدام التحديثات الاختيارية أدناه.", "L’assistant nécessite les droits administrateur. Vous pouvez aussi consulter les mises à jour facultatives."),
        ["WizardChanged"] = ("The device changed. Scan again before continuing.", "تغيّرت حالة الجهاز. أعد الفحص قبل المتابعة.", "Le périphérique a changé. Relancez l’analyse."),
        ["WizardUnsupported"] = ("The wizard is unavailable for this device or Windows architecture.", "المعالج غير متاح لهذه القطعة أو معمارية ويندوز.", "Assistant indisponible pour ce périphérique ou cette architecture."),
        ["WizardCancelled"] = ("Windows driver wizard cancelled.", "أُلغي معالج تحديث التعريف.", "Assistant de pilote annulé."),
        ["WizardSucceeded"] = ("Windows reported a driver update. Scan again to check the device.", "أبلغ ويندوز عن تحديث التعريف. أعد الفحص للتحقق من حالة الجهاز.", "Windows a signalé une mise à jour. Relancez l’analyse pour vérifier le périphérique."),
        ["WizardRestartRequired"] = ("Windows requires a restart. Save your work and restart manually before scanning again.", "يلزم إعادة تشغيل ويندوز. احفظ عملك وأعد التشغيل يدويًا قبل الفحص التالي.", "Redémarrage requis. Enregistrez votre travail et redémarrez manuellement avant la prochaine analyse."),
        ["WizardFailed"] = ("Windows did not confirm a driver update. Review the device in Device Manager.", "لم يؤكد ويندوز تحديث التعريف. راجع القطعة في إدارة الأجهزة.", "Windows n’a pas confirmé la mise à jour. Vérifiez le Gestionnaire de périphériques."),
        ["Catalog"] = ("Microsoft Update Catalog ↗", "كتالوج تحديثات Microsoft ↗", "Catalogue Microsoft ↗"),
        ["Support"] = ("Support", "دعم", "Assistance"),
        ["LinkHint"] = ("Review the exact device and Windows version before installing. Catalog search sends only the hardware ID to Microsoft.", "راجع القطعة وإصدار ويندوز قبل التثبيت. يرسل بحث الكتالوج معرّف العتاد فقط إلى Microsoft.", "Vérifiez le matériel et la version de Windows. Seul l’identifiant matériel est transmis au catalogue Microsoft."),
        ["WinCheck"] = ("Check for updates", "بحث عن تحديثات", "Rechercher les mises à jour"),
        ["WindowsHint"] = ("Check for Windows updates, then review and install them in Windows Settings.", "ابحث عن تحديثات النظام ثم راجعها وثبّتها من إعدادات ويندوز.", "Recherchez les mises à jour système, puis vérifiez et installez-les dans les paramètres Windows."),
        ["WinReady"] = ("Ready to check for system updates", "جاهز لفحص تحديثات النظام", "Prêt à vérifier les mises à jour système"),
        ["Settings"] = ("Open Windows Update", "فتح Windows Update", "Ouvrir Windows Update"),
        ["WinBusy"] = ("Checking Windows Update…", "جارٍ البحث عن تحديثات ويندوز…", "Recherche de mises à jour Windows…"),
        ["WinResults"] = ("Available updates", "التحديثات المتاحة", "Mises à jour disponibles"),
        ["WinNone"] = ("No applicable system updates were offered.", "لم تُعرض تحديثات نظام مناسبة لهذا الجهاز.", "Aucune mise à jour applicable proposée."),
        ["WinNo"] = ("Windows Update is unavailable. Check Activity for details.", "خدمة Windows Update غير متاحة. راجع سجل النشاط.", "Windows Update est indisponible. Consultez l’historique."),
        ["AppsHint"] = ("Installed applications reported by Windows", "التطبيقات المثبّتة بحسب سجل ويندوز", "Applications installées recensées par Windows"),
        ["SearchApps"] = ("Search by application or publisher", "ابحث باسم التطبيق أو الناشر", "Rechercher une application ou un éditeur"),
        ["ToolsHint"] = ("Use your scan results even when this PC has no internet connection.", "استفد من نتائج الفحص حتى إذا كان هذا الحاسوب بلا إنترنت.", "Exploitez les résultats même sans connexion Internet."),
        ["Report"] = ("Portable driver report", "تقرير تعريفات قابل للنقل", "Rapport de pilotes portable"),
        ["ReportInfo"] = ("Save an HTML file to a USB drive. Open it on a connected PC to search official sources without sharing serial numbers or your app list.", "احفظ ملف HTML على ذاكرة USB وافتحه على حاسوب متصل للبحث في المصادر الرسمية دون مشاركة الأرقام التسلسلية أو قائمة التطبيقات.", "Enregistrez le fichier HTML sur une clé USB. Ouvrez-le sur un PC connecté pour consulter les sources officielles sans numéros de série ni liste d’applications."),
        ["ExportReport"] = ("Save report", "حفظ التقرير", "Enregistrer le rapport"),
        ["Folder"] = ("Search a driver folder", "فحص مجلد تعريفات", "Rechercher dans un dossier"),
        ["FolderInfo"] = ("Look for hardware IDs in extracted INF files on a USB drive or local disk. Matches need manual review. No files are executed or installed.", "قارن معرّفات العتاد بملفات INF المفكوكة على القرص أو ذاكرة USB. تحتاج النتائج إلى مراجعة يدوية ولن يُشغّل أو يثبّت أي ملف.", "Recherchez les identifiants dans les fichiers INF décompressés sur un disque ou une clé USB. Vérification manuelle requise. Aucune exécution ni installation."),
        ["Pick"] = ("Choose folder", "اختيار مجلد", "Choisir un dossier"),
        ["Files"] = ("Files checked", "ملفات مفحوصة", "Fichiers vérifiés"),
        ["Matches"] = ("Matches", "نتائج مطابقة", "Correspondances"),
        ["Skip"] = ("Skipped", "تم تخطيها", "Ignorés"),
        ["Limited"] = ("Search limit reached", "بلغ البحث حدّه الأقصى", "Limite de recherche atteinte"),
        ["LogInfo"] = ("Activity from this session. Nothing is uploaded.", "سجل الجلسة الحالية. لا يُرفع السجل إلى الإنترنت.", "Activité de cette session. Aucun envoi du journal."),
        ["Export"] = ("Save JSON", "حفظ JSON", "Enregistrer JSON"),
        ["Saved"] = ("File saved", "تم حفظ الملف", "Fichier enregistré"),
        ["OpenFailed"] = ("Could not open the requested page.", "تعذّر فتح الصفحة المطلوبة.", "Impossible d’ouvrir la page demandée."),
        ["Launch"] = ("SmartUpdate started", "بدأ تشغيل SmartUpdate", "Démarrage de SmartUpdate"),
        ["Back"] = ("Return to scan", "العودة إلى الفحص", "Retour à l’analyse")
    };
}
