import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import '../services/tts_service.dart';

class TtsAutoToggleAction extends StatelessWidget {
  final String enabledMessage;
  final String disabledMessage;

  const TtsAutoToggleAction({
    super.key,
    this.enabledMessage = '已开启点击自动发音',
    this.disabledMessage = '已关闭点击自动发音',
  });

  @override
  Widget build(BuildContext context) {
    return ValueListenableBuilder<bool>(
      valueListenable: TtsService.instance.autoEnabledNotifier,
      builder: (context, isAuto, _) {
        return IconButton(
          icon: Icon(
            isAuto ? Icons.volume_up : Icons.volume_off_outlined,
            size: 20,
          ),
          tooltip: isAuto ? '自动发音：已开启' : '自动发音：已关闭',
          onPressed: () {
            TtsService.instance.toggleAutoEnabled();
            HapticFeedback.lightImpact();
            final messenger = ScaffoldMessenger.of(context);
            messenger.clearSnackBars();
            messenger.showSnackBar(
              SnackBar(
                content: Text(
                  TtsService.instance.isAutoEnabled ? enabledMessage : disabledMessage,
                ),
                duration: const Duration(seconds: 1),
                behavior: SnackBarBehavior.floating,
              ),
            );
          },
        );
      },
    );
  }
}

void copyWordWithSnackBar(BuildContext context, String text) {
  Clipboard.setData(ClipboardData(text: text));
  HapticFeedback.mediumImpact();
  final messenger = ScaffoldMessenger.of(context);
  messenger.clearSnackBars();
  messenger.showSnackBar(
    SnackBar(
      content: Text('已复制「$text」到剪贴板'),
      duration: const Duration(seconds: 1),
      behavior: SnackBarBehavior.floating,
    ),
  );
}
